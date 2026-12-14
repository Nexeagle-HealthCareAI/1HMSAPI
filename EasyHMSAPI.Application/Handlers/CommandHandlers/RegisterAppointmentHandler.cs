using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Data.Constants;
using EasyHMSAPI.Data.Enums;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System.Text.Json;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    public class RegisterAppointmentHandler : IRequestHandler<RegisterAppointmentRequestModel, RegisterAppointmentResponseModel>
    {
        private readonly AppDbContext _context;
        private readonly ISmsService _smsService;
        private readonly IWhatsAppMessagingService _whatsAppMessagingService;
        private readonly IEmailService _emailService;
        private readonly IMediator _mediator;
        private readonly IMemoryCache _cache;
        private readonly IUsageLimitService _usageLimitService;

        public RegisterAppointmentHandler(AppDbContext context, ISmsService smsService, IWhatsAppMessagingService whatsAppMessagingService, IEmailService emailService, IMediator mediator, IMemoryCache cache, IUsageLimitService usageLimitService)
        {
            _context = context;
            _smsService = smsService;
            _whatsAppMessagingService = whatsAppMessagingService;
            _emailService = emailService;
            _mediator = mediator;
            _cache = cache;
            _usageLimitService = usageLimitService;
        }

        public async Task<RegisterAppointmentResponseModel> Handle(RegisterAppointmentRequestModel request, CancellationToken cancellationToken)
        {
            try
            {
                // The day of a visit is the day of its own start time (India time). The browser also sends the date as UTC,
                // which put a visit before 05:30 on the previous day.
                if (request.StartAt.HasValue)
                    request.ApptDate = request.StartAt.Value.Date;

                // Check doctor status before proceeding
                var existingDoctor = await _context.Doctors
                    .Where(d => d.DoctorID == request.DoctorId && d.User.UserStatusId != (int)UserStatusEnum.Revoked)
                    .Select(x => new
                    {
                        x.User.UserStatusId,
                        x.DoctorID,
                        DoctorName = x.User.UserProfiles.FirstOrDefault()!.FullName
                    })
                    .FirstOrDefaultAsync();
                if (existingDoctor is null)
                {
                    throw new Exception("Doctor is not active or has been revoked.");
                }

                // An update may only touch this hospital's own appointment. The API checks that the
                // caller belongs to the hospital in the address, not who owns the appointment id.
                if (request.AppointmentId is not null
                    && !await _context.Appointments.AnyAsync(x => x.ApptId == request.AppointmentId && x.HospitalId == request.HospitalId, cancellationToken))
                {
                    throw new ArgumentException("Appointment not found for the given AppointmentId");
                }

                var patient = new PatientRegistration();
                if (request.Patient is not null)
                {
                    patient = await AddOrUpdatePatient(request, cancellationToken);
                }

                // Set status to 'Future' if appointment date is in the future
                var status = AppointmentBookingHelpers.ResolveInitialStatus(request.ApptDate);

                // Captured before the update below so a reschedule can evict the OLD date's
                // booked-slots cache too, not just the new one (see cache eviction after save).
                DateTime? previousApptDate = request.AppointmentId is not null
                    ? await _context.Appointments
                        .Where(x => x.ApptId == request.AppointmentId)
                        .Select(x => (DateTime?)x.ApptDate)
                        .FirstOrDefaultAsync(cancellationToken)
                    : null;

                // The fee type before this update, so a date move that turns a fee visit into a free follow-up (or the other way round) can tell the screen.
                var previousAppointmentType = request.AppointmentId is not null
                    ? await _context.Appointments
                        .Where(x => x.ApptId == request.AppointmentId)
                        .Select(x => x.AppointmentType)
                        .FirstOrDefaultAsync(cancellationToken)
                    : null;

                var (appointment, isNewAppointment, moveWarnings) = await CreateOrUpdateAppointment(request, patient, status, cancellationToken);

                (bool billRefunded, decimal refundAmount, string? refundReceiptNo) refundResult = (false, 0m, null);
                if (!isNewAppointment && request.VoidExistingChargesAndRefund)
                {
                    refundResult = await VoidExistingChargesAndRefundAsync(appointment, cancellationToken);
                }

                if(request.AppointmentId is not null)
                {
                    patient = await _context.PatientRegistrations
                        .Where(p => p.PatientId == appointment.PatientId)
                        .FirstOrDefaultAsync(cancellationToken);
                }

                // Determine appointment type based on patient history and prescription settings
                AppointmentTypeResolver.Result? typeResult = null;
                if(patient is not null)
                {
                    typeResult = await SetAppointmentType(appointment, patient, request, isNewAppointment, cancellationToken);
                    if (!isNewAppointment && previousApptDate.HasValue && previousApptDate.Value.Date != appointment.ApptDate.Date)
                    {
                        var feeNote = AppointmentMoveRules.FeeTypeChangeWarning(previousAppointmentType, appointment.AppointmentType);
                        if (feeNote != null) moveWarnings.Add(feeNote);
                    }
                }
                else
                {
                    throw new Exception("Patient not found for setting appointment type.");
                }

                // Walk-in OPD appointment creation counts toward the free-tier monthly quota --
                // only for a genuinely NEW appointment, never an edit/reschedule of an existing one.
                // No ambient transaction wraps this handler, so this is checked as late as
                // practical (immediately before the save) to minimize a unit being wasted on an
                // otherwise-successful booking that fails for an unrelated reason afterward.
                if (isNewAppointment)
                {
                    var usage = await _usageLimitService.TryConsumeAsync(request.HospitalId, cancellationToken);
                    if (!usage.Allowed)
                    {
                        // This handler has no Success flag on its response model -- every other
                        // failure path here throws (see the doctor-not-active check above and the
                        // catch blocks below), so a blocked booking must too, or the caller would
                        // read this as a successful (if messageless-to-them) appointment.
                        throw new EasyHMSAPI.Application.Exceptions.UsageLimitExceededException(usage.Message ?? "Free monthly limit reached.");
                    }
                }

                // Save appointment first to ensure ApptId exists in DB
                await _context.SaveChangesAsync(cancellationToken);

                // DoctorBookedSlotsHandler now caches its result for a short TTL (see
                // PublicDirectoryCacheKeys) — a staff booking/reschedule must not sit behind that
                // cache until it naturally expires, or the NEXT staff member checking this
                // doctor+date would see a slot as open that was just taken.
                _cache.Remove(PublicDirectoryCacheKeys.BookedSlots(appointment.HospitalId, appointment.DoctorId, appointment.ApptDate));
                // A reschedule also vacates whatever slot it moved AWAY from — evict that date too,
                // or the freed slot keeps showing as booked to everyone else until the TTL expires.
                if (previousApptDate.HasValue && previousApptDate.Value.Date != appointment.ApptDate.Date)
                {
                    _cache.Remove(PublicDirectoryCacheKeys.BookedSlots(appointment.HospitalId, appointment.DoctorId, previousApptDate.Value));
                }

                // Auto OPD billing: when the visit is chargeable (New / Old-Fee) and the billing
                // policy's OPD consult trigger is AUTO, create the encounter + consult charge and a
                // DRAFT invoice in the ledger at booking time. Best-effort — never fail the booking.
                if (isNewAppointment && typeResult?.FeeApplies == true)
                {
                    await TryAutoCreateOpdInvoice(appointment, patient, request, cancellationToken);
                }

                int? tokenNumber = null;
                if (request.AllocateToken && isNewAppointment)
                {
                    tokenNumber = await AllocateAppointmentTokenWithLocking(request, appointment, cancellationToken);
                }
                else if (request.AppointmentId is not null)
                {
                    var existingToken = await _context.AppointmentTokens
                        .FirstOrDefaultAsync(x => x.ApptId == request.AppointmentId, cancellationToken);

                    // A same-day edit of unrelated fields (payment mode, insurance, reason, ...)
                    // must never touch the token — it previously reallocated on EVERY edit
                    // regardless of what changed, silently reassigning the patient to whatever
                    // number the queue counter was currently at (out of sequence with everyone
                    // already called) and permanently orphaning their original number as a gap.
                    // Only a genuine move to a different day/doctor (the token is scoped to
                    // (DoctorId, TokenDate)) — or there being no token yet with one explicitly
                    // requested — warrants drawing a new number.
                    var needsReallocation = existingToken == null
                        ? request.AllocateToken
                        : (existingToken.TokenDate != appointment.ApptDate.Date || existingToken.DoctorId != appointment.DoctorId);

                    if (needsReallocation)
                    {
                        // The allocator rewrites this visit's token row in place. Removing the row
                        // first left it marked for deletion, so the new number was lost on save.
                        tokenNumber = await AllocateAppointmentTokenWithLocking(request, appointment, cancellationToken);
                    }
                    else
                    {
                        tokenNumber = existingToken?.TokenNo;
                    }
                }

                // Notify the patient of the change: a brand-new booking gets the existing
                // WhatsApp confirmation. Editing an existing appointment sends an EMAIL instead,
                // never WhatsApp -- re-firing the same "your appointment is booked" WhatsApp
                // template on every edit (even one that only tweaks payment mode or insurance)
                // was noisy and easy for a patient to mistake for a second, duplicate booking.
                bool isReminderSent = false;
                var hospitalName = await _context.Hospitals
                    .Where(h => h.HospitalID == request.HospitalId)
                    .Select(h => h.Name)
                    .FirstOrDefaultAsync(cancellationToken);
                var doctorName = existingDoctor.DoctorName;
                var appointmentDate = appointment.ApptDate.Date.ToString("dd-MM-yyyy");
                var appointmentTime = appointment.StartAt.ToString("HH:mm");

                if (isNewAppointment && !string.IsNullOrWhiteSpace(patient.Mobile))
                {
                    var token = string.Empty;
                    if (tokenNumber.HasValue && tokenNumber.Value > 0)
                    {
                        var groupIndex = (tokenNumber.Value - 1) / 30;
                        var prefix = (char)(65 + groupIndex);
                        var num = ((tokenNumber.Value - 1) % 30) + 1;
                        token = $"{prefix}-{num}";
                    }
                    else if (tokenNumber.HasValue)
                    {
                        token = tokenNumber.Value.ToString();
                    }
                    isReminderSent = await _whatsAppMessagingService.SendAppointmentConfirmationAsync(
                        patient.Mobile,
                        patient.FullName ?? string.Empty,
                        hospitalName ?? string.Empty,
                        doctorName,
                        token,
                        appointmentDate,
                        appointmentTime);
                }
                else if (!isNewAppointment && !string.IsNullOrWhiteSpace(patient.Email))
                {
                    try
                    {
                        var html = $"<p>Dear {patient.FullName},</p>" +
                                   $"<p>Your appointment with {doctorName} at {hospitalName} has been updated.</p>" +
                                   $"<p><b>Date:</b> {appointmentDate}<br/><b>Time:</b> {appointmentTime}</p>";
                        isReminderSent = await _emailService.SendInvitationEmailAsync(patient.Email, "Your appointment has been updated", html);
                    }
                    catch
                    {
                        // Best-effort -- never fail the edit because the SMTP provider is down.
                    }
                }

                var message = "Appointment registered successfully";
                if (refundResult.billRefunded)
                    message += $". ₹{refundResult.refundAmount:0.##} was refunded (receipt {refundResult.refundReceiptNo}) and the prior consultation bill was voided.";

                return new RegisterAppointmentResponseModel
                {
                    PatientId = patient.PatientId,
                    AppointmentId = appointment.ApptId,
                    Status = status,
                    TokenNumber = tokenNumber,
                    IsReminderSent = isReminderSent,
                    Message = message,
                    BillRefunded = refundResult.billRefunded,
                    RefundAmount = refundResult.billRefunded ? refundResult.refundAmount : null,
                    RefundReceiptNo = refundResult.refundReceiptNo,
                    Warnings = moveWarnings
                };
            }
            catch (EasyHMSAPI.Application.Exceptions.PatientMismatchException)
            {
                throw;
            }
            catch (EasyHMSAPI.Application.Exceptions.PatientChangeException)
            {
                throw;
            }
            catch (EasyHMSAPI.Application.Exceptions.AppointmentChangeException)
            {
                throw;
            }
            catch (EasyHMSAPI.Application.Exceptions.UsageLimitExceededException)
            {
                // Pass through unchanged -- a clean, user-facing message, not the diagnostic dump
                // the catch-alls below build for genuine failures.
                throw;
            }
            catch (DbUpdateException dbEx)
            {
                var msg = "Failed to register appointment, Db Exception" + dbEx + dbEx.InnerException + dbEx.StackTrace;
                throw new Exception(msg);
            }
            catch (Exception ex)
            {
                var msg = "Failed to register appointment" + ex + ex.InnerException + ex.StackTrace;
                throw new Exception(msg);
            }
        }

        private async Task<PatientRegistration> AddOrUpdatePatient(RegisterAppointmentRequestModel request, CancellationToken cancellationToken)
        {
            // Editing an existing appointment: resolve its actual PatientId up front so
            // FindOrCreatePatientAsync updates that exact record instead of re-matching by
            // Mobile+FullName (see its own comment for why that match alone isn't safe here).
            string? existingPatientId = null;
            if (request.AppointmentId is not null)
            {
                existingPatientId = await _context.Appointments
                    .Where(x => x.ApptId == request.AppointmentId)
                    .Select(x => x.PatientId)
                    .FirstOrDefaultAsync(cancellationToken);
            }

            // A new booking for a patient picked from the list: use that patient, never a look-alike. Matching by
            // mobile and name alone made a second copy of the patient as soon as one detail differed. An id that is not
            // a patient of this hospital (a new patient's generated id, or an old screen's) is ignored.
            var chosenExistingPatient = false;
            if (existingPatientId is null && request.AppointmentId is null && !string.IsNullOrWhiteSpace(request.Patient?.PatientId))
            {
                var chosenId = request.Patient!.PatientId!;
                var chosen = await _context.PatientRegistrations
                    .AnyAsync(p => p.HospitalId == request.HospitalId && p.PatientId == chosenId && p.MergedIntoPatientId == null, cancellationToken);
                if (chosen)
                {
                    existingPatientId = chosenId;
                    chosenExistingPatient = true;
                }
            }

            // An edit corrects this visit's patient; it never swaps in another one. Only an id that
            // belongs to a real patient is refused: older screens send a made-up id after the name
            // is retyped, and that is simply ignored.
            var sentPatientId = request.Patient?.PatientId;
            if (existingPatientId is not null
                && !string.IsNullOrWhiteSpace(sentPatientId)
                && !string.Equals(sentPatientId, existingPatientId, StringComparison.OrdinalIgnoreCase)
                && await _context.PatientRegistrations.AnyAsync(p => p.HospitalId == request.HospitalId && p.PatientId == sentPatientId, cancellationToken))
            {
                throw new EasyHMSAPI.Application.Exceptions.PatientMismatchException(
                    "This appointment belongs to another patient. To book for a different patient, please cancel this appointment and book a new one.");
            }

            // A correction to the visit's own patient: name, age and gender are judged against the saved record. A plain
            // correction is allowed and logged; a bigger one needs a reason, or an admin's approval (appointment standardisation step 1).
            if (existingPatientId is not null && request.Patient is not null)
            {
                var current = await _context.PatientRegistrations
                    .FirstOrDefaultAsync(p => p.HospitalId == request.HospitalId && p.PatientId == existingPatientId, cancellationToken);
                if (current is not null)
                {
                    await PatientDetailChangeGuard.CheckAndLogAsync(_context, current, request.Patient, new PatientChangeContext
                    {
                        HospitalId = request.HospitalId,
                        CallerUserId = request.UserId,
                        AppointmentId = request.AppointmentId,
                        Source = chosenExistingPatient ? "appointment-booking" : "appointment-edit",
                        Reason = request.PatientChangeReason,
                        IdentityDocumentSeen = request.PatientChangeIdentityDocumentSeen,
                    }, DateTime.UtcNow, cancellationToken);
                }
            }

            return await AppointmentBookingHelpers.FindOrCreatePatientAsync(_context, request.Patient, request.HospitalId, request.UserId, existingPatientId, cancellationToken);
        }

        private async Task<(Appointment appointment, bool isNewAppointment, List<AppointmentChangeWarning> warnings)> CreateOrUpdateAppointment(RegisterAppointmentRequestModel request, PatientRegistration patient, string statusCode, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(request.UserId);

            bool isNew = false;
            var warnings = new List<AppointmentChangeWarning>();
            if (request.AppointmentId is not null)
            {
                var existingAppointment = await _context.Appointments
                    .Where(x => x.ApptId == request.AppointmentId)
                    .FirstOrDefaultAsync(cancellationToken);
                if(existingAppointment is not null)
                {
                    var moved = existingAppointment.DoctorId != request.DoctorId
                        || existingAppointment.ApptDate.Date != request.ApptDate.Date;

                    // Moving a visit (another doctor, day or time) follows the move rules. Editing only the patient or the
                    // payment details is not a move and is never blocked by them.
                    var fromDoctorId = existingAppointment.DoctorId;
                    var fromStart = existingAppointment.StartAt;
                    var timeChanged = request.StartAt.HasValue && !AppointmentMoveRules.SameMinute(request.StartAt.Value, existingAppointment.StartAt);
                    var scheduleChange = moved || timeChanged;
                    var nowIst = AppointmentMoveRules.IstNow(DateTime.UtcNow);
                    var explicitMinutes = request.SlotTimeInMinutes.HasValue && request.SlotTimeInMinutes.Value > 0 ? request.SlotTimeInMinutes.Value : 15;
                    if (scheduleChange)
                    {
                        if (!AppointmentMoveRules.StatusAllowsMove(existingAppointment.CurrentStatusCode))
                            throw new EasyHMSAPI.Application.Exceptions.AppointmentChangeException("APPT_CHANGE_BLOCKED_STATUS", AppointmentMoveRules.BlockedMessage(existingAppointment.CurrentStatusCode));

                        if (request.ApptDate.Date < nowIst.Date
                            || (request.StartAt.HasValue && AppointmentMoveRules.HasEnded(request.StartAt.Value, explicitMinutes, nowIst)))
                            throw new EasyHMSAPI.Application.Exceptions.AppointmentChangeException("APPT_CHANGE_PAST", AppointmentMoveRules.PastMessage);

                        var newDay = request.ApptDate.Date;
                        var doctorOff = await _context.DoctorTimeOffs.AnyAsync(t => t.DoctorID == request.DoctorId
                            && t.HospitalId == request.HospitalId
                            && t.FromDate.Date <= newDay && t.ToDate.Date >= newDay, cancellationToken);
                        if (doctorOff)
                            throw new EasyHMSAPI.Application.Exceptions.AppointmentChangeException("APPT_CHANGE_DOCTOR_OFF", AppointmentMoveRules.DoctorOffMessage(newDay));
                    }

                    if(existingAppointment.DoctorId != request.DoctorId)
                    {
                        existingAppointment.DoctorId = request.DoctorId;
                    }
                    if(request.ReferredByReferrerId is not null)
                    {
                        existingAppointment.ReferredByReferrerId = request.ReferredByReferrerId;
                        existingAppointment.ReferrerRelation = string.IsNullOrWhiteSpace(request.ReferrerRelation) ? null : request.ReferrerRelation;
                    }
                    if (!string.IsNullOrWhiteSpace(request.Reason))
                    {
                        existingAppointment.Reason = request.Reason;
                    }
                    if (!string.IsNullOrWhiteSpace(request.Patient?.InsuranceId))
                    {
                        existingAppointment.InsuranceId = request.Patient.InsuranceId;
                    }
                    if (!string.IsNullOrWhiteSpace(request.Patient?.PaymentMode))
                    {
                        existingAppointment.PaymentMode = request.Patient.PaymentMode;
                    }
                    if(existingAppointment.ApptDate.Date != request.ApptDate.Date)
                    {
                        existingAppointment.ApptDate = request.ApptDate;
                        var newStatus = AppointmentBookingHelpers.ResolveInitialStatus(request.ApptDate);
                        existingAppointment.CurrentStatusCode = newStatus;
                        existingAppointment.LastStatusCodeAt = DateTime.UtcNow;
                        var history = string.IsNullOrEmpty(existingAppointment.StatusHistoryJson)
                        ? new List<object>()
                        : JsonSerializer.Deserialize<List<object>>(existingAppointment.StatusHistoryJson) ?? new List<object>();
                        history.Add(new { status = newStatus, timestamp = DateTime.UtcNow });
                        existingAppointment.StatusHistoryJson = JsonSerializer.Serialize(history);
                    }

                    // A caller that explicitly picks a slot (the full edit form) is honored directly,
                    // no auto-search. A caller that doesn't (RescheduleDialog's date-only reschedule)
                    // gets the first available slot when the doctor or day changes, and otherwise
                    // keeps the visit's own time.
                    if (request.StartAt.HasValue)
                    {
                        var explicitDuration = request.SlotTimeInMinutes.HasValue && request.SlotTimeInMinutes.Value > 0 ? request.SlotTimeInMinutes.Value : 15;
                        existingAppointment.StartAt = request.StartAt.Value;
                        existingAppointment.EndAt = request.StartAt.Value.AddMinutes(explicitDuration);
                    }
                    else if (moved)
                    {
                        var bookedSlots = await (from a in _context.Appointments
                                                 join d in _context.Doctors on a.DoctorId equals d.DoctorID
                                                 join u in _context.Users on d.UserID equals u.UserID
                                                 where a.DoctorId == request.DoctorId && a.HospitalId == request.HospitalId && a.ApptDate.Date == request.ApptDate.Date && u.UserStatusId != (int)UserStatusEnum.Revoked && a.CurrentStatusCode != AppConstants.AppointmentStatus_Cancelled
                                                 select a.StartAt.TimeOfDay)
                                         .ToListAsync(cancellationToken);

                        var requestDate = request.ApptDate.Date;

                        var overrideShifts = await _context.DoctorShiftOverrides
                            .Where(o => o.DoctorID == request.DoctorId &&
                                      o.HospitalId == request.HospitalId &&
                                      o.StartDate <= requestDate &&
                                      (!o.EndDate.HasValue || o.EndDate >= requestDate))
                            .OrderBy(o => o.StartTime)
                            .ToListAsync(cancellationToken);

                        var shiftDetails = new List<ShiftDayDetailsModel>();
                        if (overrideShifts.Count > 0)
                        {
                            shiftDetails = overrideShifts
                                .Select(shift => new ShiftDayDetailsModel
                                {
                                    OverrideId = shift.OverrideID,
                                    ShiftName = shift.ShiftName,
                                    StartTime = shift.StartTime,
                                    EndTime = shift.EndTime,
                                    SlotDurationInMinutes = shift.SlotDurationInMinutes,
                                    RecurringDays = shift.RecurringDays
                                })
                                .ToList();
                        }
                        else
                        {
                            shiftDetails = await _context.DoctorShiftTemplates
                                .Where(t => t.IsActive)
                                .OrderBy(t => t.StartTime)
                                .Select(t => new ShiftDayDetailsModel
                                {
                                    ShiftName = t.ShiftName,
                                    StartTime = t.StartTime,
                                    EndTime = t.EndTime,
                                    SlotDurationInMinutes = t.SlotDurationInMinutes
                                })
                                .ToListAsync(cancellationToken);
                        }

                        int slotDurationMinutes = shiftDetails.FirstOrDefault()?.SlotDurationInMinutes ?? 10;
                        // For today, slots that have already ended are skipped.
                        TimeSpan? notBefore = requestDate == nowIst.Date ? nowIst.TimeOfDay : null;
                        var availableSlotStart = FindFirstAvailableSlot(bookedSlots, shiftDetails, slotDurationMinutes, request.ApptDate, notBefore);

                        // Whatever happens, StartAt/EndAt must land on the SAME calendar date as the
                        // ApptDate we just set above — every appointment-listing query (Future
                        // Appointments, Doc Board Upcoming, the availability calendar) buckets by
                        // StartAt, not ApptDate. Leaving StartAt on the old date here made a
                        // rescheduled appointment silently vanish from every one of those views even
                        // though ApptDate itself, and the "success" response, both looked correct.
                        var resolvedSlotStart = availableSlotStart
                            ?? request.ApptDate.Date.Add(existingAppointment.StartAt.TimeOfDay);
                        if (AppointmentMoveRules.HasEnded(resolvedSlotStart, slotDurationMinutes, nowIst))
                            throw new EasyHMSAPI.Application.Exceptions.AppointmentChangeException("APPT_CHANGE_PAST", AppointmentMoveRules.NoFreeTimeTodayMessage);
                        existingAppointment.StartAt = resolvedSlotStart;
                        request.StartAt = resolvedSlotStart;
                        existingAppointment.EndAt = resolvedSlotStart.AddMinutes(slotDurationMinutes);
                    }

                    if (scheduleChange)
                    {
                        var finalStart = existingAppointment.StartAt;
                        var minuteStart = new DateTime(finalStart.Year, finalStart.Month, finalStart.Day, finalStart.Hour, finalStart.Minute, 0);
                        var clash = await _context.Appointments.CountAsync(a => a.ApptId != existingAppointment.ApptId
                            && a.HospitalId == request.HospitalId && a.DoctorId == request.DoctorId
                            && a.CurrentStatusCode != AppConstants.AppointmentStatus_Cancelled
                            && a.StartAt >= minuteStart && a.StartAt < minuteStart.AddMinutes(1), cancellationToken);
                        // Overbooking is allowed (D-05): the visit is saved, and the screen is told.
                        if (clash > 0)
                            warnings.Add(new AppointmentChangeWarning { Code = "SLOT_OCCUPIED", Message = $"{clash} other visit(s) are already booked at {finalStart:HH:mm} with this doctor. This visit has been saved at the same time." });

                        if (request.StartAt.HasValue)
                        {
                            var day = existingAppointment.ApptDate.Date;
                            var tod = finalStart.TimeOfDay;
                            var shifts = await _context.DoctorShiftOverrides
                                .Where(o => o.DoctorID == request.DoctorId && o.HospitalId == request.HospitalId
                                    && o.StartDate <= day && (!o.EndDate.HasValue || o.EndDate >= day))
                                .Select(o => new { o.StartTime, o.EndTime })
                                .ToListAsync(cancellationToken);
                            if (shifts.Count > 0 && !shifts.Any(s => s.StartTime <= tod && tod < s.EndTime))
                                warnings.Add(new AppointmentChangeWarning { Code = "OUTSIDE_SHIFT", Message = "This time is outside the doctor's usual hours for that day. The visit has been saved." });
                        }

                        // A line in the visit's history: who moved it, and from where to where.
                        var moveHistory = string.IsNullOrEmpty(existingAppointment.StatusHistoryJson)
                            ? new List<object>()
                            : JsonSerializer.Deserialize<List<object>>(existingAppointment.StatusHistoryJson) ?? new List<object>();
                        moveHistory.Add(new
                        {
                            change = "moved",
                            timestamp = DateTime.UtcNow,
                            by = request.UserId,
                            fromDoctorId,
                            toDoctorId = request.DoctorId,
                            from = fromStart.ToString("yyyy-MM-dd HH:mm"),
                            to = finalStart.ToString("yyyy-MM-dd HH:mm"),
                        });
                        existingAppointment.StatusHistoryJson = JsonSerializer.Serialize(moveHistory);

                        // Reminders already sent were for the old time. Clear them so the new time gets its own.
                        existingAppointment.ConfirmationSentAt = null;
                        existingAppointment.MorningReminderSentAt = null;
                        existingAppointment.BeforeVisitReminderSentAt = null;
                    }

                    return (existingAppointment, isNew, warnings);
                }
                else
                {
                    throw new ArgumentException("Appointment not found for the given AppointmentId");
                }
            }
            else
            {
                if (request.StartAt is null)
                    throw new ArgumentNullException(nameof(request.StartAt));
                if(patient.PatientId is null)
                    throw new Exception("PatientId cannot be null when creating an appointment");

                var appointment = new Appointment
                {
                    ApptId = Guid.NewGuid(),
                    HospitalId = request.HospitalId,
                    DoctorId = request.DoctorId,
                    PatientId = patient.PatientId,
                    ApptDate = request.ApptDate,
                    StartAt = request.StartAt.Value,
                    EndAt = request.StartAt.Value
                            .AddMinutes((request.SlotTimeInMinutes ?? 15) > 0 ? (request.SlotTimeInMinutes ?? 15) : 15),
                    CurrentStatusCode = statusCode,
                    Reason = request.Reason ?? string.Empty,
                    InsuranceId = !string.IsNullOrWhiteSpace(request?.Patient?.InsuranceId) ? request.Patient?.InsuranceId : null,
                    PaymentMode = !string.IsNullOrWhiteSpace(request?.Patient?.PaymentMode) ? request.Patient?.PaymentMode : "CASH",
                    StatusHistoryJson = $"[{{\"status\":\"{statusCode}\",\"timestamp\":\"{DateTime.UtcNow:o}\"}}]",
                    LastStatusCodeAt = DateTime.UtcNow,
                    CreatedAt = DateTime.UtcNow,
                    CreatedBy = request?.UserId,
                    AppointmentType = null,
                    ReferredByReferrerId = request?.ReferredByReferrerId,
                    ReferrerRelation = string.IsNullOrWhiteSpace(request?.ReferrerRelation) ? null : request!.ReferrerRelation
                };
                _context.Appointments.Add(appointment);
                isNew = true;

                return (appointment, isNew, warnings);
            }
        }

        private async Task<AppointmentTypeResolver.Result> SetAppointmentType(Appointment appointment, PatientRegistration patient, RegisterAppointmentRequestModel request, bool isNewAppointment, CancellationToken cancellationToken)
        {
            // Delegated to the shared resolver so the booking decision and the consult-timeline
            // preview always agree. Inputs mirror the previous inline logic exactly.
            // On an update the visit's own patient decides the type. The id and name sent by the
            // screen are only used for a new booking.
            var result = await AppointmentTypeResolver.ResolveAsync(
                _context,
                request.HospitalId,
                isNewAppointment ? request.Patient?.PatientId : null,
                patient.PatientId,
                isNewAppointment ? request.Patient?.FullName : null,
                request.DoctorId,
                appointment.ApptDate,
                request.AppointmentId,
                cancellationToken);

            appointment.AppointmentType = result.AppointmentType;
            appointment.ValidUptoDate = result.ValidUptoDate;
            return result;
        }

        // Creates the OPD encounter + consult charge (CreateChargeEventHandler self-gates on the
        // AUTO policy and skips Old/No-Fee), then a DRAFT invoice for the posted charge. Best-effort:
        // any failure (e.g. number series not configured) is swallowed so the booking still succeeds.
        private async Task TryAutoCreateOpdInvoice(Appointment appointment, PatientRegistration patient, RegisterAppointmentRequestModel request, CancellationToken cancellationToken)
        {
            try
            {
                if (string.IsNullOrEmpty(patient.PatientId)) return;

                var policy = await _context.BillingPolicy
                    .FirstOrDefaultAsync(p => p.HospitalId == request.HospitalId, cancellationToken);
                if (!string.Equals(policy?.OpdConsultTrigger, "AUTO", StringComparison.OrdinalIgnoreCase))
                    return;

                var charge = await _mediator.Send(new CreateChargeEventRequestModel
                {
                    PatientId = patient.PatientId,
                    HospitalId = request.HospitalId,
                    EncounterType = "OPD",
                    AppointmentId = appointment.ApptId,
                    LoggedInUserName = request.UserId?.ToString(),
                }, cancellationToken);

                var data = charge?.Data;
                var hasCharge = data != null && (data.ConsultChargePosted || data.ConsultAlreadyCharged) && data.ConsultFee > 0;
                if (charge?.Success != true || data == null || !hasCharge)
                    return;

                await _mediator.Send(new CreateDraftInvoiceRequestModel
                {
                    PatientId = patient.PatientId,
                    HospitalId = request.HospitalId,
                    EncounterId = data.EncounterId,
                    LoggedInUserName = request.UserId?.ToString(),
                }, cancellationToken);
            }
            catch
            {
                // Non-fatal: the bill can still be created later from the Add Bill popup.
            }
        }

        // Reschedule opt-in: void this visit's posted charges/invoice and auto-refund whatever was
        // already collected — mirrors CancelAppointmentHandler's void-then-refund logic, except the
        // encounter itself is left Open (the visit continues on the new date, not torn down).
        private async Task<(bool billRefunded, decimal refundAmount, string? refundReceiptNo)> VoidExistingChargesAndRefundAsync(
            Appointment appointment, CancellationToken cancellationToken)
        {
            var billEncounter = await _context.Encounter
                .FirstOrDefaultAsync(e => e.SourceType == "Appointments"
                                       && e.SourceId == appointment.ApptId
                                       && e.StatusCode != BillingConstants.EncounterStatus.Cancelled,
                                       cancellationToken);
            if (billEncounter == null)
                return (false, 0m, null);

            var now = DateTime.UtcNow;

            var paidTotal = await _context.BillingPayment
                .Where(p => p.EncounterId == billEncounter.EncounterId
                         && p.PaymentType == BillingConstants.PaymentType.Payment)
                .SumAsync(p => (decimal?)p.Amount, cancellationToken) ?? 0m;
            var refundedAlready = await _context.BillingPayment
                .Where(p => p.EncounterId == billEncounter.EncounterId
                         && p.PaymentType == BillingConstants.PaymentType.Refund)
                .SumAsync(p => (decimal?)p.Amount, cancellationToken) ?? 0m;
            var netCollected = paidTotal - refundedAlready;

            bool billRefunded = false;
            decimal refundAmount = 0m;
            string? refundReceiptNo = null;

            if (netCollected > 0)
            {
                var lastMode = await _context.BillingPayment
                    .Where(p => p.EncounterId == billEncounter.EncounterId
                             && p.PaymentType == BillingConstants.PaymentType.Payment)
                    .OrderByDescending(p => p.PaidAt)
                    .Select(p => p.PaymentMode)
                    .FirstOrDefaultAsync(cancellationToken);

                var rcptSeries = await NumberSeriesDefaults.GetOrCreateAsync(
                    _context, appointment.HospitalId, BillingConstants.NumberSeriesCode.Receipt, "SYSTEM", cancellationToken);
                rcptSeries.CurrentValue++;
                refundReceiptNo = NumberSeriesFormatter.Format(
                    rcptSeries.Prefix, rcptSeries.YearFormat, rcptSeries.Separator, rcptSeries.PadLength, rcptSeries.CurrentValue);
                rcptSeries.UpdatedAt = now;
                rcptSeries.UpdatedBy = "SYSTEM";

                _context.BillingPayment.Add(new BillingPayment
                {
                    PaymentId = Guid.NewGuid(),
                    HospitalId = appointment.HospitalId,
                    PatientId = billEncounter.PatientId,
                    EncounterId = billEncounter.EncounterId,
                    ReceiptNo = refundReceiptNo,
                    PaymentType = BillingConstants.PaymentType.Refund,
                    PaymentMode = lastMode,
                    PaymentDescription = "Auto refund — appointment rescheduled",
                    Amount = netCollected,
                    PaidAt = now,
                    CreatedAt = now,
                    CreatedBy = "SYSTEM",
                    UpdatedAt = now,
                    UpdatedBy = "SYSTEM"
                });

                var allocations = await _context.BillingPaymentAllocation
                    .Where(a => a.EncounterId == billEncounter.EncounterId)
                    .ToListAsync(cancellationToken);
                if (allocations.Count > 0)
                {
                    var allocationIds = allocations.Select(a => a.AllocationId).ToList();
                    var allocationCharges = await _context.BillingPaymentAllocationCharge
                        .Where(ac => allocationIds.Contains(ac.AllocationId))
                        .ToListAsync(cancellationToken);
                    if (allocationCharges.Count > 0)
                        _context.BillingPaymentAllocationCharge.RemoveRange(allocationCharges);
                    _context.BillingPaymentAllocation.RemoveRange(allocations);
                }

                billRefunded = true;
                refundAmount = netCollected;
            }

            var charges = await _context.BillingChargeEvent
                .Where(c => c.EncounterId == billEncounter.EncounterId
                         && c.StatusCode != BillingConstants.ChargeEventStatus.Void)
                .ToListAsync(cancellationToken);
            foreach (var c in charges)
            {
                c.StatusCode = BillingConstants.ChargeEventStatus.Void;
                c.VoidedAt = now;
                c.VoidedBy = "SYSTEM";
                c.VoidReason = "Appointment rescheduled";
                c.UpdatedAt = now;
                c.UpdatedBy = "SYSTEM";
            }

            var invoices = await _context.BillingInvoice
                .Where(i => i.EncounterId == billEncounter.EncounterId
                         && i.StatusCode != BillingConstants.InvoiceStatus.Cancelled)
                .ToListAsync(cancellationToken);
            foreach (var inv in invoices)
            {
                inv.StatusCode = BillingConstants.InvoiceStatus.Cancelled;
                inv.UpdatedAt = now;
                inv.UpdatedBy = "SYSTEM";
            }

            return (billRefunded, refundAmount, refundReceiptNo);
        }

        private static DateTime? FindFirstAvailableSlot(List<TimeSpan> bookedSlots, List<ShiftDayDetailsModel> shiftDetails, int slotDurationMinutes, DateTime appointmentDate, TimeSpan? notBefore = null)
        {
            foreach (var shift in shiftDetails)
            {
                var currentSlotStart = shift.StartTime ?? TimeSpan.Zero;
                var shiftEndTime = shift.EndTime ?? TimeSpan.Zero;
                
                while (currentSlotStart.Add(TimeSpan.FromMinutes(slotDurationMinutes)) <= shiftEndTime)
                {
                    var ended = notBefore.HasValue && currentSlotStart.Add(TimeSpan.FromMinutes(slotDurationMinutes)) <= notBefore.Value;
                    if (!ended && !bookedSlots.Contains(currentSlotStart))
                    {
                        return appointmentDate.Date.Add(currentSlotStart);
                    }
                    currentSlotStart = currentSlotStart.Add(TimeSpan.FromMinutes(slotDurationMinutes));
                }
            }
            
            return null;
        }

        private Task<int?> AllocateAppointmentTokenWithLocking(RegisterAppointmentRequestModel request, Appointment appointment, CancellationToken cancellationToken)
        {
            return AppointmentBookingHelpers.AllocateTokenWithLockingAsync(_context, request.HospitalId, request.DoctorId, request.ApptDate, appointment.ApptId, cancellationToken);
        }
    }
}
