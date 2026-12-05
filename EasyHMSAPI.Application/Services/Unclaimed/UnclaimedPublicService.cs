using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Services.Unclaimed
{
    /// <summary>What Doctor Dekho calls (/public/unclaimed, /public/help-calls). Only published doctors, only public fields.</summary>
    public interface IUnclaimedPublicService
    {
        Task<UnclaimedListResult> ListAsync(string? city, string? specialtyCategory, string? search, int page, int pageSize, CancellationToken ct);
        Task<UnclaimedDoctorPublic?> GetAsync(Guid doctorId, CancellationToken ct);
        Task<List<SpecialtyCount>> SpecialtyCountsAsync(string? city, CancellationToken ct);
        Task<List<PartnerAlternative>> AlternativesAsync(Guid doctorId, CancellationToken ct);
        Task<Result> CreateRequestAsync(string mobile, CreateRequestBody body, CancellationToken ct);
        Task<Result> CreateUnverifiedRequestAsync(CreateRequestBody body, CancellationToken ct);
        Task<List<RequestPublic>> MyRequestsAsync(string mobile, CancellationToken ct);
        Task<Result> CancelAsync(string mobile, Guid requestId, CancellationToken ct);
        Task<Result> ReportAsync(Guid doctorId, ReportBody body, CancellationToken ct);
        Task<Result> LeadAsync(LeadBody body, CancellationToken ct);
        Task<Result> CreateHelpCallAsync(string mobile, HelpCallBody body, CancellationToken ct);
        Task<List<HelpCallRow>> MyHelpCallsAsync(string mobile, CancellationToken ct);
        Task<Result> GetAnswerAsync(string token, CancellationToken ct);
        Task<Result> AnswerAsync(string token, AnswerBody body, CancellationToken ct);
        Task<Result> GetClinicLinkAsync(string token, CancellationToken ct);
        Task<Result> AnswerClinicLinkAsync(string token, ClinicAnswerBody body, CancellationToken ct);
        Task<Result> StopClinicMessagesAsync(string token, CancellationToken ct);
    }

    public class UnclaimedPublicService : IUnclaimedPublicService
    {
        public const string DefaultConsentText = "Doctor Dekho will contact the clinic to arrange this. We share your name, mobile number and preferred time with the clinic only for this request.";
        private const int MaxOpenRequestsPerMobile = 3, MaxDaysAhead = 30, MaxOpenHelpCallsPerMobile = 2;

        private readonly AppDbContext _db;
        private readonly IWhatsAppMessagingService _whatsApp;
        private readonly ILogger<UnclaimedPublicService> _logger;
        private readonly UnclaimedOptions _options;
        /// <summary>The clock (tests set it).</summary>
        public Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

        public UnclaimedPublicService(AppDbContext db, IWhatsAppMessagingService whatsApp, IConfiguration config, ILogger<UnclaimedPublicService> logger)
        {
            _db = db;
            _whatsApp = whatsApp;
            _logger = logger;
            _options = UnclaimedOptions.From(config);
        }

        // ---- Profiles ---------------------------------------------------------------------------------------------------------

        public async Task<UnclaimedListResult> ListAsync(string? city, string? specialtyCategory, string? search, int page, int pageSize, CancellationToken ct)
        {
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 1, 50);
            var q = _db.UnclaimedDoctors.AsNoTracking().Where(d => d.Status == UnclaimedRules.DoctorPublished);
            if (!string.IsNullOrWhiteSpace(specialtyCategory))
            {
                var specIds = await _db.MedicalSpecialities.AsNoTracking().Where(s => s.PatientFacingCategory == specialtyCategory).Select(s => s.SpecialityId).ToListAsync(ct);
                q = q.Where(d => specIds.Contains(d.SpecialityId));
            }
            if (!string.IsNullOrWhiteSpace(city))
            {
                var c = city.Trim();
                var clinicIds = await _db.UnclaimedClinics.AsNoTracking().Where(x => x.City == c && x.Status == "active").Select(x => x.ClinicId).ToListAsync(ct);
                var doctorIds = await _db.UnclaimedChambers.AsNoTracking().Where(x => clinicIds.Contains(x.ClinicId)).Select(x => x.DoctorId).Distinct().ToListAsync(ct);
                q = q.Where(d => doctorIds.Contains(d.DoctorId));
            }
            if (!string.IsNullOrWhiteSpace(search))
            {
                var s = search.Trim();
                q = q.Where(d => d.FullName.Contains(s) || (d.FocusAreas != null && d.FocusAreas.Contains(s)));
            }
            var total = await q.CountAsync(ct);
            var doctors = await q.OrderByDescending(d => d.LastVerifiedAt).ThenBy(d => d.FullName).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
            return new UnclaimedListResult { Items = await UnclaimedData.ToPublicAsync(_db, doctors, ct), Total = total, Page = page, PageSize = pageSize };
        }

        public async Task<UnclaimedDoctorPublic?> GetAsync(Guid doctorId, CancellationToken ct)
        {
            var d = await _db.UnclaimedDoctors.AsNoTracking().FirstOrDefaultAsync(x => x.DoctorId == doctorId, ct);
            if (d == null) return null;
            if (d.Status == UnclaimedRules.DoctorClaimed && d.ClaimedDoctorId != null) return new UnclaimedDoctorPublic { Id = d.DoctorId, ClaimedDoctorId = d.ClaimedDoctorId };
            if (d.Status != UnclaimedRules.DoctorPublished) return null;
            return (await UnclaimedData.ToPublicAsync(_db, new[] { d }, ct))[0];
        }

        public async Task<List<SpecialtyCount>> SpecialtyCountsAsync(string? city, CancellationToken ct)
        {
            var rows = await (from d in _db.UnclaimedDoctors.AsNoTracking()
                              where d.Status == UnclaimedRules.DoctorPublished
                              join ch in _db.UnclaimedChambers.AsNoTracking() on d.DoctorId equals ch.DoctorId
                              join cl in _db.UnclaimedClinics.AsNoTracking() on ch.ClinicId equals cl.ClinicId
                              join s in _db.MedicalSpecialities.AsNoTracking() on d.SpecialityId equals s.SpecialityId
                              where cl.Status == "active" && s.PatientFacingCategory != null
                              select new { d.DoctorId, Category = s.PatientFacingCategory!, cl.City }).Distinct().ToListAsync(ct);
            if (!string.IsNullOrWhiteSpace(city)) rows = rows.Where(r => string.Equals(r.City, city.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            return rows.GroupBy(r => (r.Category, r.City)).Select(g => new SpecialtyCount(g.Key.Category, g.Key.City, g.Count()))
                .OrderBy(x => x.City).ThenBy(x => x.Category).ToList();
        }

        public async Task<List<PartnerAlternative>> AlternativesAsync(Guid doctorId, CancellationToken ct)
        {
            var d = await _db.UnclaimedDoctors.AsNoTracking().FirstOrDefaultAsync(x => x.DoctorId == doctorId, ct);
            if (d == null) return new();
            var category = await _db.MedicalSpecialities.AsNoTracking().Where(s => s.SpecialityId == d.SpecialityId).Select(s => s.PatientFacingCategory).FirstOrDefaultAsync(ct);
            var city = await (from ch in _db.UnclaimedChambers.AsNoTracking()
                              join cl in _db.UnclaimedClinics.AsNoTracking() on ch.ClinicId equals cl.ClinicId
                              where ch.DoctorId == doctorId
                              orderby ch.IsPrimary descending
                              select cl.City).FirstOrDefaultAsync(ct);
            return await UnclaimedData.PartnersAsync(_db, category, city, 2, ct);
        }

        // ---- Requests ---------------------------------------------------------------------------------------------------------

        public async Task<Result> CreateRequestAsync(string mobile, CreateRequestBody body, CancellationToken ct)
        {
            if (!body.Consent) return Result.Bad("Please agree to share your details with the clinic.");
            if (string.IsNullOrWhiteSpace(body.PatientName)) return Result.Bad("Please give the patient's name.");
            var source = body.Source is "app" ? "app" : "web";
            var r = await CreateAsync(mobile, body, source, null, null, UnclaimedRules.ActorPatient, mobile, ct);
            return r;
        }

        /// <summary>
        /// A request from a patient who gave a name and mobile number without the WhatsApp code. The number may be wrong or made up,
        /// so the request goes only to the team's call list (never straight to the clinic) and nothing is sent to the number until
        /// the team has called the patient.
        /// </summary>
        public async Task<Result> CreateUnverifiedRequestAsync(CreateRequestBody body, CancellationToken ct)
        {
            if (!body.Consent) return Result.Bad("Please agree to share your details with the clinic.");
            if (string.IsNullOrWhiteSpace(body.PatientName)) return Result.Bad("Please give the patient's name.");
            var mobile = UnclaimedRules.CleanMobile(body.Mobile);
            if (mobile == null) return Result.Bad("Please give a 10-digit mobile number we can call.");
            // A number nobody has proved can't fill the team's call list: a few open requests at a time.
            var open = await _db.AppointmentRequests.CountAsync(r => r.PatientMobile == mobile && !r.MobileVerified
                && (r.Status == UnclaimedRules.New || r.Status == UnclaimedRules.Calling), ct);
            if (open >= 3) return Result.Bad("We already have requests from this number. The Doctor Dekho team will call you soon.", 429);
            var source = body.Source is "app" ? "app" : "web";
            return await CreateAsync(mobile, body, source, null, null, UnclaimedRules.ActorPatient, mobile, ct, mobileVerified: false);
        }

        /// <summary>Checks and saves a request, routes it (clinic link or staff call) and tells the patient. Used by the patient, by
        /// staff after a help call, and by a rebook or free follow-up.</summary>
        internal async Task<Result> CreateAsync(string mobile, CreateRequestBody body, string source, Guid? rebookOf, Guid? helpCallId,
            string actorType, string? actorId, CancellationToken ct, bool mobileVerified = true)
        {
            var now = Now();
            var clean = UnclaimedRules.CleanMobile(mobile);
            if (clean == null) return Result.Bad("A valid mobile number is needed.");
            var slot = (body.PreferredSlot ?? "").Trim().ToLowerInvariant();
            if (!UnclaimedRules.Slots.Contains(slot)) return Result.Bad("Choose morning, afternoon or evening.");

            var doctor = await _db.UnclaimedDoctors.AsNoTracking().FirstOrDefaultAsync(d => d.DoctorId == body.DoctorId, ct);
            if (doctor == null || doctor.Status != UnclaimedRules.DoctorPublished) return Result.Bad("This doctor can't take requests now.", 404);
            var chamber = await _db.UnclaimedChambers.AsNoTracking().FirstOrDefaultAsync(c => c.ChamberId == body.ChamberId && c.DoctorId == body.DoctorId, ct);
            if (chamber == null) return Result.Bad("Choose where you want to see the doctor.");
            var clinic = await _db.UnclaimedClinics.AsNoTracking().FirstOrDefaultAsync(c => c.ClinicId == chamber.ClinicId, ct);
            if (clinic == null || clinic.Status != "active" || !clinic.AcceptsRequests) return Result.Bad("This clinic doesn't take requests through Doctor Dekho yet. Please call the clinic.");

            var today = UnclaimedRules.ToIst(now).Date;
            var date = body.PreferredDate.Date;
            if (date < today || date > today.AddDays(MaxDaysAhead)) return Result.Bad("Choose a day in the next 30 days.");
            if (!UnclaimedRules.SitsOn(chamber.ScheduleJson, date)) return Result.Bad("The doctor doesn't sit at this clinic on that day.");

            var open = await _db.AppointmentRequests.AsNoTracking()
                .Where(r => r.PatientMobile == clean && (r.Status == UnclaimedRules.New || r.Status == UnclaimedRules.Calling || r.Status == UnclaimedRules.Sent || r.Status == UnclaimedRules.Suggested))
                .ToListAsync(ct);
            var same = open.FirstOrDefault(r => r.DoctorId == body.DoctorId && r.PreferredDate.Date == date);
            if (same != null) return Result.Fine(new CreatedRequest(same.Reference, same.RequestId, same.DueAt, UnclaimedRules.PromiseText(same.CreatedAt), true));
            if (open.Count >= MaxOpenRequestsPerMobile) return Result.Bad("You already have 3 requests waiting. We'll confirm those first.", 429);

            var r = new AppointmentRequest
            {
                RequestId = Guid.NewGuid(), Reference = await UnclaimedData.UniqueReferenceAsync(_db, "DD", ct), DoctorId = doctor.DoctorId, ChamberId = chamber.ChamberId,
                PatientName = UnclaimedData.Cut(body.PatientName, 150), PatientMobile = clean, PatientAge = body.PatientAge is > 0 and < 120 ? body.PatientAge : null,
                PatientGender = body.PatientGender is "male" or "female" or "other" ? body.PatientGender : null, Reason = UnclaimedData.Cut(body.Reason, 300),
                PreferredDate = date, PreferredSlot = slot, Language = UnclaimedData.CleanLanguage(body.Language),
                ConsentText = UnclaimedData.Cut(body.ConsentText, 1000) ?? DefaultConsentText, ConsentAt = now,
                Status = UnclaimedRules.New, DueAt = UnclaimedRules.DueAt(now), Source = source, RebookOfRequestId = rebookOf, HelpCallId = helpCallId,
                CreatedAt = now, UpdatedAt = now, MobileVerified = mobileVerified,
            };
            _db.AppointmentRequests.Add(r);
            UnclaimedData.AddEvent(_db, r, actorType, actorId, UnclaimedRules.New,
                !mobileVerified ? "Number not verified: call the patient first" : rebookOf != null ? "Follows an earlier request" : null, null, now);

            // Route: a WhatsApp link to an opted-in clinic in office hours, otherwise the staff call queue. A request whose number
            // isn't verified always goes to the staff call queue.
            if (mobileVerified && UnclaimedRules.Route(clinic, now) == UnclaimedRules.RouteLink)
            {
                var (token, hash) = UnclaimedRules.NewClinicToken();
                var sent = await UnclaimedMessages.SendClinicRequestAsync(_whatsApp, clinic, doctor.FullName, r, token);
                if (sent.Accepted)
                {
                    _db.ClinicRequestLinks.Add(new ClinicRequestLink { LinkId = Guid.NewGuid(), RequestId = r.RequestId, TokenHash = hash, CreatedAt = now, ExpiresAt = now + UnclaimedRules.ClinicLinkLife });
                    r.Route = UnclaimedRules.RouteLink;
                    r.LinkSentAt = now;
                    r.Status = UnclaimedRules.Sent;
                    UnclaimedData.AddEvent(_db, r, UnclaimedRules.ActorSystem, null, UnclaimedRules.Sent, "Link sent to the clinic", UnclaimedMessages.ClinicRequest, now);
                }
                else r.Route = UnclaimedRules.RouteCall;
            }
            else r.Route = UnclaimedRules.RouteCall;

            await UnclaimedData.NotifyAsync(_db, _whatsApp, UnclaimedMessages.Received, r, _options.LinkSecret, now, ct);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Unclaimed request {Reference} for doctor {DoctorId}, route {Route}", r.Reference, r.DoctorId, r.Route);
            return Result.Fine(new CreatedRequest(r.Reference, r.RequestId, r.DueAt, UnclaimedRules.PromiseText(now), false));
        }

        public async Task<List<RequestPublic>> MyRequestsAsync(string mobile, CancellationToken ct)
        {
            var clean = UnclaimedRules.CleanMobile(mobile);
            if (clean == null) return new();
            var list = await _db.AppointmentRequests.AsNoTracking().Where(r => r.PatientMobile == clean).OrderByDescending(r => r.CreatedAt).Take(50).ToListAsync(ct);
            return await ToPublicAsync(list, ct);
        }

        private async Task<List<RequestPublic>> ToPublicAsync(List<AppointmentRequest> list, CancellationToken ct)
        {
            var doctorIds = list.Select(r => r.DoctorId).Distinct().ToList();
            var chamberIds = list.Select(r => r.ChamberId).Distinct().ToList();
            var names = await _db.UnclaimedDoctors.AsNoTracking().Where(d => doctorIds.Contains(d.DoctorId)).ToDictionaryAsync(d => d.DoctorId, d => d.FullName, ct);
            var chambers = await _db.UnclaimedChambers.AsNoTracking().Where(c => chamberIds.Contains(c.ChamberId)).ToDictionaryAsync(c => c.ChamberId, c => c.ClinicId, ct);
            var clinicIds = chambers.Values.Distinct().ToList();
            var clinics = await _db.UnclaimedClinics.AsNoTracking().Where(c => clinicIds.Contains(c.ClinicId)).ToDictionaryAsync(c => c.ClinicId, ct);
            var now = Now();
            return list.Select(r =>
            {
                var clinic = chambers.TryGetValue(r.ChamberId, out var cid) && clinics.TryGetValue(cid, out var c) ? c : null;
                return new RequestPublic
                {
                    Id = r.RequestId, Reference = r.Reference, DoctorId = r.DoctorId, DoctorName = names.GetValueOrDefault(r.DoctorId, "Doctor"),
                    ClinicName = clinic?.Name ?? "", ClinicCity = clinic?.City, PreferredDate = r.PreferredDate, PreferredSlot = r.PreferredSlot, Status = r.Status,
                    ConfirmedDate = r.ConfirmedDate, ConfirmedTime = r.ConfirmedTime, TokenNote = r.TokenNote, SuggestedDate = r.SuggestedDate,
                    SuggestedTime = r.SuggestedTime, DueAt = r.DueAt, CreatedAt = r.CreatedAt, VisitOutcome = r.VisitOutcome,
                    FeedbackGiven = r.FeedbackAt != null, FollowUpDueOn = r.FollowUpDueOn, CanAnswer = CanAnswer(r, now),
                };
            }).ToList();
        }

        /// <summary>The answers the patient's answer page may offer now.</summary>
        public static List<string> CanAnswer(AppointmentRequest r, DateTime nowUtc)
        {
            var a = new List<string>();
            var today = UnclaimedRules.ToIst(nowUtc).Date;
            if (UnclaimedRules.IsOpen(r.Status)) a.Add("cancel");
            if (r.Status == UnclaimedRules.Suggested) { a.Add("accept"); a.Add("other_doctor"); }
            if (r.Status == UnclaimedRules.Confirmed && r.ConfirmedDate != null)
            {
                if (r.ConfirmedDate.Value.Date >= today) a.Add("cant_come");
                if (r.ConfirmedDate.Value.Date <= today && r.VisitOutcome == null) { a.Add("went"); a.Add("didnt_go"); }
            }
            if (r.Status == UnclaimedRules.Visited && r.FeedbackAt == null) a.Add("feedback");
            if (r.Status is UnclaimedRules.NoShow or UnclaimedRules.Cancelled or UnclaimedRules.Declined or UnclaimedRules.Expired) a.Add("rebook");
            if (r.Status == UnclaimedRules.Visited && r.FollowUpDueOn != null && r.FollowUpDueOn.Value.Date >= today) a.Add("followup");
            return a;
        }

        public async Task<Result> CancelAsync(string mobile, Guid requestId, CancellationToken ct)
        {
            var clean = UnclaimedRules.CleanMobile(mobile);
            var r = await _db.AppointmentRequests.FirstOrDefaultAsync(x => x.RequestId == requestId && x.PatientMobile == clean, ct);
            if (r == null) return Result.Bad("Request not found.", 404);
            if (!UnclaimedData.Move(_db, r, UnclaimedRules.Cancelled, UnclaimedRules.ActorPatient, clean, "Cancelled by the patient", Now()))
                return Result.Bad("This request can't be cancelled now.", 409);
            await _db.SaveChangesAsync(ct);
            return Result.Fine(new { status = r.Status });
        }

        // ---- Answers from WhatsApp buttons (signed link, no sign-in) -------------------------------------------------------

        private async Task<AppointmentRequest?> ByTokenAsync(string token, CancellationToken ct)
        {
            var id = UnclaimedRules.ReadPatientToken(token, _options.LinkSecret);
            return id == null ? null : await _db.AppointmentRequests.FirstOrDefaultAsync(r => r.RequestId == id.Value, ct);
        }

        public async Task<Result> GetAnswerAsync(string token, CancellationToken ct)
        {
            var r = await ByTokenAsync(token, ct);
            if (r == null || r.AnonymisedAt != null) return Result.Bad("This link is not valid.", 404);
            var view = (await ToPublicAsync(new List<AppointmentRequest> { r }, ct))[0];
            var alternatives = r.Status is UnclaimedRules.Declined or UnclaimedRules.Expired or UnclaimedRules.NoShow or UnclaimedRules.Cancelled
                || UnclaimedRules.DelayNoticeDue(r, Now()) || r.DelayNoticeSentAt != null
                ? await AlternativesAsync(r.DoctorId, ct) : new List<PartnerAlternative>();
            return Result.Fine(new { request = view, alternatives });
        }

        public async Task<Result> AnswerAsync(string token, AnswerBody body, CancellationToken ct)
        {
            var r = await ByTokenAsync(token, ct);
            if (r == null || r.AnonymisedAt != null) return Result.Bad("This link is not valid.", 404);
            var now = Now();
            var action = (body.Action ?? "").Trim().ToLowerInvariant();
            if (!CanAnswer(r, now).Contains(action is "followup_yes" or "followup_no" ? "followup" : action))
                return Result.Bad("This has already been answered.", 409);
            var actor = r.PatientMobile;
            object? extra = null;

            switch (action)
            {
                case "cancel":
                case "cant_come":
                    UnclaimedData.Move(_db, r, UnclaimedRules.Cancelled, UnclaimedRules.ActorPatient, actor, action == "cant_come" ? "Patient can't come" : "Cancelled by the patient", now);
                    extra = new { alternatives = await AlternativesAsync(r.DoctorId, ct) };
                    break;
                case "accept":
                    r.ConfirmedDate = r.SuggestedDate;
                    r.ConfirmedTime = r.SuggestedTime;
                    UnclaimedData.Move(_db, r, UnclaimedRules.Confirmed, UnclaimedRules.ActorPatient, actor, "Patient accepted the suggested time", now);
                    await UnclaimedData.NotifyAsync(_db, _whatsApp, UnclaimedMessages.Confirmed, r, _options.LinkSecret, now, ct);
                    break;
                case "other_doctor":
                    UnclaimedData.Move(_db, r, UnclaimedRules.Cancelled, UnclaimedRules.ActorPatient, actor, "Patient wants another doctor", now);
                    extra = new { alternatives = await AlternativesAsync(r.DoctorId, ct) };
                    break;
                case "went":
                case "didnt_go":
                {
                    var days = await _db.UnclaimedChambers.AsNoTracking().Where(c => c.ChamberId == r.ChamberId).Select(c => c.FreeFollowUpDays).FirstOrDefaultAsync(ct);
                    var status = UnclaimedRules.ApplyVisitAnswer(r, action == "went" ? UnclaimedRules.Went : UnclaimedRules.DidNotGo, days, now);
                    if (status == null) return Result.Bad("This has already been answered.", 409);
                    UnclaimedData.AddEvent(_db, r, UnclaimedRules.ActorPatient, actor, status, action == "went" ? "Patient went" : "Patient didn't go", null, now);
                    if (action == "didnt_go") extra = new { alternatives = await AlternativesAsync(r.DoctorId, ct) };
                    break;
                }
                case "feedback":
                    if (!UnclaimedRules.ApplyFeedback(r, body.Overall, body.OnTime, now)) return Result.Bad("Choose an answer.");
                    UnclaimedData.AddEvent(_db, r, UnclaimedRules.ActorPatient, actor, null, "Private feedback", null, now);
                    break;
                case "rebook":
                    if (body.Choice == "same_doctor")
                    {
                        if (body.PreferredDate == null) return Result.Bad("Choose a day.");
                        var made = await CreateAsync(r.PatientMobile!, new CreateRequestBody
                        {
                            DoctorId = r.DoctorId, ChamberId = r.ChamberId, PreferredDate = body.PreferredDate.Value, PreferredSlot = body.PreferredSlot ?? r.PreferredSlot,
                            PatientName = r.PatientName, PatientAge = r.PatientAge, PatientGender = r.PatientGender, Language = r.Language, Consent = true, ConsentText = r.ConsentText,
                        }, "rebook", r.RequestId, null, UnclaimedRules.ActorPatient, actor, ct);
                        return made;
                    }
                    UnclaimedData.AddEvent(_db, r, UnclaimedRules.ActorPatient, actor, null, body.Choice == "other_doctor" ? "Patient will choose another doctor" : "Patient said no thanks to another time", null, now);
                    if (body.Choice == "other_doctor") extra = new { alternatives = await AlternativesAsync(r.DoctorId, ct) };
                    break;
                case "followup_yes":
                {
                    if (body.PreferredDate == null) return Result.Bad("Choose a day.");
                    r.FollowUpReminderSentAt ??= now;
                    var made = await CreateAsync(r.PatientMobile!, new CreateRequestBody
                    {
                        DoctorId = r.DoctorId, ChamberId = r.ChamberId, PreferredDate = body.PreferredDate.Value, PreferredSlot = body.PreferredSlot ?? r.PreferredSlot,
                        PatientName = r.PatientName, PatientAge = r.PatientAge, PatientGender = r.PatientGender, Language = r.Language, Consent = true, ConsentText = r.ConsentText,
                    }, "followup", r.RequestId, null, UnclaimedRules.ActorPatient, actor, ct);
                    return made;
                }
                case "followup_no":
                    r.FollowUpReminderSentAt ??= now;
                    r.FollowUpDueOn = null;
                    r.UpdatedAt = now;
                    UnclaimedData.AddEvent(_db, r, UnclaimedRules.ActorPatient, actor, null, "Free follow-up not needed", null, now);
                    break;
                default:
                    return Result.Bad("Unknown answer.");
            }
            await _db.SaveChangesAsync(ct);
            return Result.Fine(new { status = r.Status, extra });
        }

        // ---- Clinic link (phase 2) --------------------------------------------------------------------------------------------

        private async Task<(ClinicRequestLink? Link, AppointmentRequest? Request)> ClinicLinkAsync(string token, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(token) || token.Length > 100) return (null, null);
            var hash = UnclaimedRules.HashToken(token);
            var link = await _db.ClinicRequestLinks.FirstOrDefaultAsync(l => l.TokenHash == hash, ct);
            if (link == null) return (null, null);
            var r = await _db.AppointmentRequests.FirstOrDefaultAsync(x => x.RequestId == link.RequestId, ct);
            return (link, r);
        }

        private async Task<ClinicLinkView> ClinicViewAsync(ClinicRequestLink link, AppointmentRequest r, CancellationToken ct)
        {
            var c = await UnclaimedData.ContextAsync(_db, r, "", ct);
            return new ClinicLinkView
            {
                ClinicName = c.Clinic?.Name ?? "", DoctorName = c.DoctorName,
                PatientFirstName = (r.PatientName ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "",
                PatientAge = r.PatientAge, PatientGender = r.PatientGender, PreferredDate = r.PreferredDate, PreferredSlot = r.PreferredSlot,
                Days = UnclaimedRules.ScheduleDays(c.Chamber?.ScheduleJson), Answered = link.UsedAt != null, Status = r.Status,
                PatientMobile = link.UsedAction == "confirm" && r.Status is UnclaimedRules.Confirmed or UnclaimedRules.Visited ? r.PatientMobile : null,
            };
        }

        public async Task<Result> GetClinicLinkAsync(string token, CancellationToken ct)
        {
            var (link, r) = await ClinicLinkAsync(token, ct);
            if (link == null || r == null || r.AnonymisedAt != null) return Result.Bad("This link is not valid.", 404);
            if (link.UsedAt == null && Now() > link.ExpiresAt) return Result.Bad("This link has expired. Our team will call you about this request.", 410);
            link.OpenedAt ??= Now();
            await _db.SaveChangesAsync(ct);
            return Result.Fine(await ClinicViewAsync(link, r, ct));
        }

        public async Task<Result> AnswerClinicLinkAsync(string token, ClinicAnswerBody body, CancellationToken ct)
        {
            var (link, r) = await ClinicLinkAsync(token, ct);
            var now = Now();
            if (link == null || r == null || r.AnonymisedAt != null) return Result.Bad("This link is not valid.", 404);
            if (link.UsedAt != null) return Result.Bad("This request has already been answered.", 409);
            if (now > link.ExpiresAt) return Result.Bad("This link has expired. Our team will call you about this request.", 410);
            if (!UnclaimedRules.IsOpen(r.Status)) return Result.Bad("This request is already closed.", 409);

            var action = (body.Action ?? "").Trim().ToLowerInvariant();
            string kind;
            switch (action)
            {
                case "confirm":
                    r.ConfirmedDate = (body.Date ?? r.PreferredDate).Date;
                    r.ConfirmedTime = UnclaimedRules.ParseTime(body.Time) != null ? body.Time!.Trim() : null;
                    r.TokenNote = UnclaimedData.Cut(body.TokenNote, 200);
                    if (!UnclaimedData.Move(_db, r, UnclaimedRules.Confirmed, UnclaimedRules.ActorClinic, null, "Clinic confirmed by link", now)) return Result.Bad("This request is already closed.", 409);
                    kind = UnclaimedMessages.Confirmed;
                    break;
                case "suggest":
                    if (body.Date == null) return Result.Bad("Choose the day you can see the patient.");
                    r.SuggestedDate = body.Date.Value.Date;
                    r.SuggestedTime = UnclaimedRules.ParseTime(body.Time) != null ? body.Time!.Trim() : null;
                    if (!UnclaimedData.Move(_db, r, UnclaimedRules.Suggested, UnclaimedRules.ActorClinic, null, "Clinic suggested another time", now)) return Result.Bad("This request is already closed.", 409);
                    kind = UnclaimedMessages.AlternativeTime;
                    break;
                case "decline":
                    r.ClinicResponseNote = UnclaimedData.Cut(body.Note, 500);
                    if (!UnclaimedData.Move(_db, r, UnclaimedRules.Declined, UnclaimedRules.ActorClinic, null, "Clinic declined by link", now)) return Result.Bad("This request is already closed.", 409);
                    kind = UnclaimedMessages.Declined;
                    break;
                default:
                    return Result.Bad("Choose Confirm, Suggest another time or Decline.");
            }
            link.UsedAt = now;
            link.UsedAction = action;
            r.LinkAnsweredAt = now;
            await UnclaimedData.NotifyAsync(_db, _whatsApp, kind, r, _options.LinkSecret, now, ct);
            await _db.SaveChangesAsync(ct);
            return Result.Fine(await ClinicViewAsync(link, r, ct));
        }

        public async Task<Result> StopClinicMessagesAsync(string token, CancellationToken ct)
        {
            var (link, r) = await ClinicLinkAsync(token, ct);
            if (link == null || r == null) return Result.Bad("This link is not valid.", 404);
            var clinicId = await _db.UnclaimedChambers.Where(c => c.ChamberId == r.ChamberId).Select(c => c.ClinicId).FirstOrDefaultAsync(ct);
            var clinic = await _db.UnclaimedClinics.FirstOrDefaultAsync(c => c.ClinicId == clinicId, ct);
            if (clinic == null) return Result.Bad("This link is not valid.", 404);
            var now = Now();
            clinic.WhatsAppOptedOutAt ??= now;
            clinic.UpdatedAt = now;
            clinic.UpdatedBy = "clinic (stop link)";
            UnclaimedData.AddEvent(_db, r, UnclaimedRules.ActorClinic, null, null, "Clinic asked to stop WhatsApp messages", null, now);
            await _db.SaveChangesAsync(ct);
            return Result.Fine(new { stopped = true });
        }

        // ---- Reports and leads ------------------------------------------------------------------------------------------------

        public async Task<Result> ReportAsync(Guid doctorId, ReportBody body, CancellationToken ct)
        {
            var d = await _db.UnclaimedDoctors.FirstOrDefaultAsync(x => x.DoctorId == doctorId && x.Status == UnclaimedRules.DoctorPublished, ct);
            if (d == null) return Result.Bad("Doctor not found.", 404);
            var now = Now();
            var reason = body.Kind == "remove_me" ? "Doctor asked to be removed (delist within 48 hours)" : "Reported as incorrect";
            d.ReviewFlaggedAt = now;
            d.ReviewFlagReason = UnclaimedData.Cut(reason + (string.IsNullOrWhiteSpace(body.Note) ? "" : ": " + body.Note), 200);
            d.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            return Result.Fine(new { received = true });
        }

        public async Task<Result> LeadAsync(LeadBody body, CancellationToken ct)
        {
            var action = (body.Action ?? "").Trim().ToLowerInvariant();
            if (action is not ("call" or "directions" or "profile_view")) return Result.Bad("Unknown action.");
            if (!await _db.UnclaimedDoctors.AnyAsync(d => d.DoctorId == body.DoctorId && d.Status == UnclaimedRules.DoctorPublished, ct)) return Result.Bad("Doctor not found.", 404);
            var now = Now();
            var session = UnclaimedData.Cut(body.SessionId, 64);
            if (session != null)
            {
                var since = now.AddMinutes(-10);
                if (await _db.UnclaimedLeads.AnyAsync(l => l.DoctorId == body.DoctorId && l.Action == action && l.SessionId == session && l.At >= since, ct))
                    return Result.Fine(new { counted = false });
            }
            _db.UnclaimedLeads.Add(new UnclaimedLead
            {
                LeadId = Guid.NewGuid(), DoctorId = body.DoctorId, ClinicId = body.ClinicId, Action = action, SessionId = session, At = now,
                Source = body.Source == "app" ? "app" : "web",
            });
            await _db.SaveChangesAsync(ct);
            return Result.Fine(new { counted = true });
        }

        // ---- Help calls (option 5) --------------------------------------------------------------------------------------------

        public async Task<Result> CreateHelpCallAsync(string mobile, HelpCallBody body, CancellationToken ct)
        {
            if (!body.Consent) return Result.Bad("Please agree that a helper may call you.");
            var clean = UnclaimedRules.CleanMobile(mobile);
            if (clean == null) return Result.Bad("A valid mobile number is needed.");
            var callBy = UnclaimedRules.HelpCallBy.Contains(body.CallBy ?? "") ? body.CallBy! : "within_hour";
            var openCount = await _db.HelpCalls.CountAsync(c => c.PatientMobile == clean && (c.Status == "new" || c.Status == "calling" || c.Status == "no_answer"), ct);
            if (openCount >= MaxOpenHelpCallsPerMobile) return Result.Bad("We already have your call request. A helper will call you soon.", 429);
            var now = Now();
            var call = new HelpCall
            {
                CallId = Guid.NewGuid(), Reference = await UnclaimedData.UniqueReferenceAsync(_db, "HC", ct), PatientMobile = clean,
                PatientName = UnclaimedData.Cut(body.PatientName, 150), Town = UnclaimedData.Cut(body.Town, 100), Topic = UnclaimedData.Cut(body.Topic, 60),
                Words = UnclaimedData.Cut(body.Words, 300), Language = UnclaimedData.CleanLanguage(body.Language), CallBy = callBy,
                FromPage = body.FromPage is "doctor_page" or "empty_search" or "list" or "vita" ? body.FromPage : null,
                ConsentText = UnclaimedData.Cut(body.ConsentText, 1000) ?? "I agree that a Doctor Dekho helper may call me and see what I wrote here.",
                ConsentAt = now, Status = "new", DueAt = UnclaimedRules.HelpCallDueAt(callBy, now), CreatedAt = now, UpdatedAt = now,
            };
            _db.HelpCalls.Add(call);
            UnclaimedData.AddEvent(_db, call, UnclaimedRules.ActorPatient, clean, "new", null, null, now);
            var sent = await UnclaimedMessages.SendHelpCallAsync(_whatsApp, UnclaimedMessages.HelpCallReceived, call);
            UnclaimedData.AddEvent(_db, call, UnclaimedRules.ActorSystem, null, null, sent.Accepted ? null : "WhatsApp did not accept the message", UnclaimedMessages.HelpCallReceived, now);
            await _db.SaveChangesAsync(ct);
            return Result.Fine(new { reference = call.Reference, callId = call.CallId, dueAt = call.DueAt, callBy = UnclaimedMessages.CallByText(call) });
        }

        public async Task<List<HelpCallRow>> MyHelpCallsAsync(string mobile, CancellationToken ct)
        {
            var clean = UnclaimedRules.CleanMobile(mobile);
            if (clean == null) return new();
            var now = Now();
            return (await _db.HelpCalls.AsNoTracking().Where(c => c.PatientMobile == clean).OrderByDescending(c => c.CreatedAt).Take(20).ToListAsync(ct))
                .Select(c => new HelpCallRow
                {
                    Id = c.CallId, Reference = c.Reference, Topic = c.Topic, Town = c.Town, Status = c.Status, DueAt = c.DueAt, CallBy = c.CallBy,
                    Language = c.Language, CreatedAt = c.CreatedAt, Overdue = UnclaimedRules.IsHelpCallOpen(c.Status) && now > c.DueAt,
                }).ToList();
        }
    }
}
