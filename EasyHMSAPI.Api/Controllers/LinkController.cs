using EasyHMSAPI.Api.Common;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.Services.HospitalLink;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Api.Controllers
{
    /// <summary>
    /// The connected-app API (NexMarket). Every call needs a HospitalLinkKey in X-Link-Key (LinkKeyFilter): the key picks
    /// the hospital and its permissions decide what each call may do and which fields leave 1HMS. Every call is logged in
    /// HospitalLinkCall, which the hospital admin sees in Settings › Connected apps › Activity.
    /// </summary>
    [ExcludeFromCodeCoverage]
    [ApiController]
    [Route("link")]
    [AllowAnonymous]
    [SkipHospitalAccessCheck]
    [ServiceFilter(typeof(LinkKeyFilter))]
    [EnableRateLimiting("PerIpPolicy")]
    public class LinkController : ControllerBase
    {
        private const int PageSize = 500;
        private readonly AppDbContext _db;
        private readonly IMediator _mediator;
        private readonly IBlobStorageService _blobs;
        private readonly IConfiguration _config;
        private readonly ILogger<LinkController> _logger;

        public LinkController(AppDbContext db, IMediator mediator, IBlobStorageService blobs, IConfiguration config, ILogger<LinkController> logger)
        {
            _db = db;
            _mediator = mediator;
            _blobs = blobs;
            _config = config;
            _logger = logger;
        }

        private LinkContext Ctx => (LinkContext)HttpContext.Items[LinkKeyFilter.ItemKey]!;

        private async Task LogAsync(string? patientId, int? records, string result = "done", string? detail = null)
        {
            var c = Ctx;
            _db.HospitalLinkCalls.Add(new HospitalLinkCall
            {
                CallId = Guid.NewGuid(), KeyId = c.KeyId, HospitalId = c.HospitalId, At = DateTime.UtcNow,
                Action = c.Action, PatientId = patientId, Records = records, Result = result,
                Detail = detail?.Length > 400 ? detail[..400] : detail,
            });
            await _db.SaveChangesAsync();
        }

        /// <summary>The hospital's doctors (id and name; DoctorDepartments says which hospital a doctor works at), limited to the key's doctors when it names some.</summary>
        private async Task<List<(Guid Id, string Name)>> DoctorsAsync()
        {
            var c = Ctx;
            var rows = await (from d in _db.Doctors
                              join dd in _db.DoctorDepartments on d.DoctorID equals dd.DoctorID
                              join up in _db.UserProfiles on d.UserID equals up.UserID into ups
                              from up in ups.DefaultIfEmpty()
                              where dd.HospitalId == c.HospitalId
                              select new { d.DoctorID, Name = up != null ? up.FullName : null }).AsNoTracking().ToListAsync();
            return rows.Where(r => c.Scopes.AllowsDoctor(r.DoctorID)).GroupBy(r => r.DoctorID)
                .Select(g => (g.Key, g.First().Name ?? "Doctor")).ToList();
        }

        // ───────────────────────────── Who am I ─────────────────────────────

        [HttpGet("whoami")]
        [LinkAction("whoami")]
        public async Task<IActionResult> WhoAmI()
        {
            var c = Ctx;
            var h = await _db.Hospitals.AsNoTracking().Where(x => x.HospitalID == c.HospitalId).Select(x => new { x.HospitalID, x.Name, x.Location }).FirstOrDefaultAsync();
            var doctors = await DoctorsAsync();
            await LogAsync(null, null);
            return Ok(new
            {
                appName = c.AppName,
                hospital = h == null ? null : new { id = h.HospitalID, name = h.Name, location = h.Location },
                permissions = c.Scopes.Names(),
                scopes = c.Scopes,
                doctors = doctors.Select(d => new { id = d.Id, name = d.Name }),
            });
        }

        // ───────────────────────────── OPD booking ─────────────────────────────

        [HttpPost("appointments")]
        [LinkAction("appointments.book")]
        public async Task<IActionResult> Book([FromBody] PublicBookAppointmentRequestModel request, CancellationToken ct)
        {
            var c = Ctx;
            if (!c.Scopes.AllowsDoctor(request.DoctorId) || !(await DoctorsAsync()).Any(d => d.Id == request.DoctorId))
            {
                await LogAsync(null, null, "refused", "doctor not in this link");
                return StatusCode(403, new { code = "not_allowed", message = "This doctor isn't part of the link." });
            }
            request.IpAddress = null;
            request.UtmCampaign ??= c.AppName.ToLowerInvariant();
            request.ReferrerUrl ??= "link:" + c.AppName;
            var res = await _mediator.Send(request, ct);
            await LogAsync(null, res.Success ? 1 : 0, res.Success ? "done" : "failed", res.Success ? "booked OPD" : res.Message);
            return Ok(res);
        }

        private async Task<bool> OwnAppointmentAsync(Guid appointmentId) =>
            await _db.Appointments.AsNoTracking().AnyAsync(a => a.ApptId == appointmentId && a.HospitalId == Ctx.HospitalId);

        [HttpPatch("appointments/{appointmentId:guid}/cancel")]
        [LinkAction("appointments.cancel")]
        public async Task<IActionResult> Cancel(Guid appointmentId, [FromBody] PublicCancelAppointmentRequestModel request, CancellationToken ct)
        {
            if (!await OwnAppointmentAsync(appointmentId)) { await LogAsync(null, null, "refused", "not this hospital's appointment"); return NotFound(); }
            request.AppointmentId = appointmentId;
            var res = await _mediator.Send(request, ct);
            await LogAsync(null, 1, res.Success ? "done" : "failed");
            return Ok(res);
        }

        [HttpPatch("appointments/{appointmentId:guid}/reschedule")]
        [LinkAction("appointments.reschedule")]
        public async Task<IActionResult> Reschedule(Guid appointmentId, [FromBody] PublicRescheduleAppointmentRequestModel request, CancellationToken ct)
        {
            if (!await OwnAppointmentAsync(appointmentId)) { await LogAsync(null, null, "refused", "not this hospital's appointment"); return NotFound(); }
            request.AppointmentId = appointmentId;
            var res = await _mediator.Send(request, ct);
            await LogAsync(null, 1, res.Success ? "done" : "failed");
            return Ok(res);
        }

        // ───────────────────────────── Admission requests ─────────────────────────────

        public sealed class AdmissionRequestBody
        {
            public string? Mobile { get; set; }
            public string? PatientName { get; set; }
            public Guid DoctorId { get; set; }
            public DateTime? PlannedDate { get; set; }
            public string? Reason { get; set; }
            public string? Notes { get; set; }
            /// <summary>The app's own reference (NexMarket's lead id), echoed back on the request list.</summary>
            public string? AppRef { get; set; }
        }

        private string CreatedByTag => "link:" + Ctx.KeyId;

        /// <summary>
        /// A planned-admission request, through the same Admission referrals list the desk uses for a doctor's advice.
        /// The patient must already be registered in 1HMS (by mobile): an admission follows an OPD visit.
        /// </summary>
        [HttpPost("admission-requests")]
        [LinkAction("admission.request")]
        public async Task<IActionResult> RequestAdmission([FromBody] AdmissionRequestBody body, CancellationToken ct)
        {
            var c = Ctx;
            var m10 = LinkKeys.Mobile10(body.Mobile);
            if (m10 == null || body.DoctorId == Guid.Empty || string.IsNullOrWhiteSpace(body.Reason))
                return BadRequest(new { message = "Mobile, doctor and reason are needed." });
            if (!c.Scopes.AllowsDoctor(body.DoctorId) || !(await DoctorsAsync()).Any(d => d.Id == body.DoctorId))
            {
                await LogAsync(null, null, "refused", "doctor not in this link");
                return StatusCode(403, new { code = "not_allowed", message = "This doctor isn't part of the link." });
            }
            var patients = await _db.PatientRegistrations.AsNoTracking()
                .Where(p => p.HospitalId == c.HospitalId && p.Mobile != null && p.Mobile.EndsWith(m10) && p.MergedIntoPatientId == null)
                .Select(p => new { p.PatientId, p.FullName, p.RegisteredAt }).ToListAsync(ct);
            var name = (body.PatientName ?? "").Trim();
            var match = patients.Where(p => p.PatientId != null)
                .OrderByDescending(p => name.Length > 0 && p.FullName != null && p.FullName.Equals(name, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(p => p.RegisteredAt).FirstOrDefault();
            if (match == null)
            {
                await LogAsync(null, 0, "refused", "patient not registered");
                return NotFound(new { code = "patient_not_found", message = "No patient with this mobile is registered in 1HMS yet. Book an OPD visit first." });
            }
            var open = await _db.AdmissionReferrals.AsNoTracking().AnyAsync(r => r.HospitalId == c.HospitalId && r.PatientId == match.PatientId && r.StatusCode == "PENDING" && r.CreatedBy == CreatedByTag, ct);
            if (open)
            {
                await LogAsync(match.PatientId, 0, "refused", "already requested");
                return Conflict(new { code = "already_requested", message = "An admission request for this patient is already waiting for the desk." });
            }
            var now = DateTime.UtcNow;
            var notes = string.Join("\n", new[] { body.Notes?.Trim(), $"From {c.AppName}" + (string.IsNullOrWhiteSpace(body.AppRef) ? "" : $" (ref {body.AppRef!.Trim()})") }
                .Where(x => !string.IsNullOrWhiteSpace(x)));
            var referral = new AdmissionReferral
            {
                ReferralId = Guid.NewGuid(), HospitalId = c.HospitalId, PatientId = match.PatientId!, ReferringDoctorId = body.DoctorId,
                ProcedureName = body.Reason!.Trim().Length > 200 ? body.Reason.Trim()[..200] : body.Reason.Trim(),
                ProbableAdmissionDate = body.PlannedDate?.Date, CaseType = "PLANNED", Notes = notes, StatusCode = "PENDING",
                CreatedAt = now, CreatedBy = CreatedByTag, UpdatedAt = now, UpdatedBy = CreatedByTag,
            };
            _db.AdmissionReferrals.Add(referral);
            _db.AdmissionReferralStatusHistories.Add(new AdmissionReferralStatusHistory
            {
                HistoryId = Guid.NewGuid(), ReferralId = referral.ReferralId, StatusCode = "PENDING", ChangedAt = now, ChangedBy = CreatedByTag,
                Notes = "Requested from " + c.AppName,
            });
            await _db.SaveChangesAsync(ct);
            await LogAsync(match.PatientId, 1, "done", "admission requested");
            return Ok(new { referralId = referral.ReferralId, patientId = match.PatientId, status = "pending" });
        }

        /// <summary>The requests this app made, changed since a time: pending, admitted (with the admission), not admitted or follow-up.</summary>
        [HttpGet("admission-requests")]
        [LinkAction("admission.list")]
        public async Task<IActionResult> AdmissionRequests([FromQuery] DateTime? since, CancellationToken ct)
        {
            var c = Ctx;
            var from = since ?? DateTime.UtcNow.AddDays(-60);
            var rows = await _db.AdmissionReferrals.AsNoTracking()
                .Where(r => r.HospitalId == c.HospitalId && r.CreatedBy == CreatedByTag && r.UpdatedAt > from)
                .OrderBy(r => r.UpdatedAt).Take(PageSize)
                .Select(r => new
                {
                    referralId = r.ReferralId, patientId = r.PatientId, doctorId = r.ReferringDoctorId, plannedDate = r.ProbableAdmissionDate,
                    status = r.StatusCode == "CONVERTED" ? "admitted" : r.StatusCode == "NOT_ADMITTED" ? "declined" : r.StatusCode == "FOLLOW_UP" ? "follow_up" : "pending",
                    reason = r.NotAdmittedReason, followUpDate = r.FollowUpDate, admissionId = r.ConvertedAdmissionId, notes = r.Notes, updatedAt = r.UpdatedAt,
                }).ToListAsync(ct);
            await LogAsync(null, rows.Count);
            return Ok(new { items = rows });
        }

        // ───────────────────────────── Documents ─────────────────────────────

        private async Task<List<string>> PatientIdsByMobileAsync(string m10, CancellationToken ct) =>
            await _db.PatientRegistrations.AsNoTracking()
                .Where(p => p.HospitalId == Ctx.HospitalId && p.Mobile != null && p.Mobile.EndsWith(m10) && p.PatientId != null)
                .Select(p => p.PatientId!).Distinct().ToListAsync(ct);

        /// <summary>
        /// A patient's prescriptions (written or uploaded in 1HMS) and discharge letters (signed summaries on letterhead, and
        /// uploaded discharge letters), found by mobile, newest first, each kind only when the key may see it.
        /// </summary>
        [HttpGet("patients/{mobile}/documents")]
        [LinkAction("documents.list")]
        public async Task<IActionResult> Documents(string mobile, CancellationToken ct)
        {
            var c = Ctx;
            var m10 = LinkKeys.Mobile10(mobile);
            if (m10 == null) return BadRequest(new { message = "A 10-digit mobile number is needed." });
            var ids = await PatientIdsByMobileAsync(m10, ct);
            var docs = new List<LinkDocument>();
            if (ids.Count > 0 && c.Scopes.Prescriptions)
            {
                var rx = await _db.PrescriptionAttachments.AsNoTracking()
                    .Where(a => a.HospitalId == c.HospitalId && a.PatientId != null && ids.Contains(a.PatientId) && a.ReportType == "Prescription")
                    .Select(a => new { a.AttachmentId, a.PatientId, a.DoctorId, a.UploadedAt, a.FileName, a.UploadedBy }).ToListAsync(ct);
                docs.AddRange(rx.Where(a => c.Scopes.AllowsDoctor(a.DoctorId)).Select(a =>
                    new LinkDocument("rx_" + a.AttachmentId, "prescription", a.PatientId, a.DoctorId, a.UploadedAt, a.FileName ?? "Prescription.pdf", "1HMS")));
            }
            if (ids.Count > 0 && c.Scopes.Discharge)
            {
                var ds = await (from s in _db.DischargeSummary
                                join ad in _db.Admission on s.AdmissionId equals ad.AdmissionId
                                where s.HospitalId == c.HospitalId && s.PatientId != null && ids.Contains(s.PatientId) && s.IsSigned && s.PdfBlobKey != null
                                select new { s.DischargeSummaryId, s.PatientId, ad.PrimaryDoctorId, s.SignedAt, s.SignedByDoctorName }).AsNoTracking().ToListAsync(ct);
                docs.AddRange(ds.Where(s => c.Scopes.AllowsDoctor(s.PrimaryDoctorId)).Select(s =>
                    new LinkDocument("ds_" + s.DischargeSummaryId, "discharge_letter", s.PatientId, s.PrimaryDoctorId, s.SignedAt, "Discharge letter.pdf", "Signed by " + (s.SignedByDoctorName ?? "the doctor"))));
                var up = await (from d in _db.AdmissionDocument
                                join ad in _db.Admission on d.AdmissionId equals ad.AdmissionId
                                where d.HospitalId == c.HospitalId && ids.Contains(ad.PatientId) && d.DocumentName.ToLower().Contains("discharge")
                                select new { d.DocumentId, ad.PatientId, ad.PrimaryDoctorId, d.UploadedAt, d.DocumentName }).AsNoTracking().ToListAsync(ct);
                docs.AddRange(up.Where(d => c.Scopes.AllowsDoctor(d.PrimaryDoctorId)).Select(d =>
                    new LinkDocument("ad_" + d.DocumentId, "discharge_letter", d.PatientId, d.PrimaryDoctorId, d.UploadedAt, d.DocumentName, "Uploaded")));
            }
            var doctors = (await DoctorsAsync()).ToDictionary(d => d.Id, d => d.Name);
            var list = docs.OrderByDescending(d => d.Date).Select(d => new
            {
                id = d.Id, kind = d.Kind, patientId = d.PatientId, doctorId = d.DoctorId,
                doctorName = d.DoctorId != null && doctors.TryGetValue(d.DoctorId.Value, out var n) ? n : null,
                date = d.Date, fileName = d.FileName, source = d.Source,
            }).ToList();
            await LogAsync(ids.FirstOrDefault(), list.Count);
            return Ok(new { items = list });
        }

        private sealed record LinkDocument(string Id, string Kind, string? PatientId, Guid? DoctorId, DateTime? Date, string FileName, string Source);

        /// <summary>A short-lived link to one document's PDF, checked again against the key's permissions and doctors.</summary>
        [HttpGet("documents/{documentId}/file")]
        [LinkAction("documents.list")]
        public async Task<IActionResult> DocumentFile(string documentId, CancellationToken ct)
        {
            var c = Ctx;
            var parts = (documentId ?? "").Split('_', 2);
            if (parts.Length != 2 || !Guid.TryParse(parts[1], out var id)) return NotFound();
            string? url = null, fileName = null, patientId = null;
            switch (parts[0])
            {
                case "rx" when c.Scopes.Prescriptions:
                {
                    var a = await _db.PrescriptionAttachments.AsNoTracking().FirstOrDefaultAsync(x => x.AttachmentId == id && x.HospitalId == c.HospitalId && x.ReportType == "Prescription", ct);
                    if (a == null || !c.Scopes.AllowsDoctor(a.DoctorId)) break;
                    url = await _blobs.RefreshUrlAsync(_config["BlobStorage:PrescriptionAttachmentsContainer"] ?? "", $"{a.AttachmentId}_", a.StorageUrl, ct);
                    fileName = a.FileName ?? "Prescription.pdf"; patientId = a.PatientId;
                    break;
                }
                case "ds" when c.Scopes.Discharge:
                {
                    var s = await (from x in _db.DischargeSummary
                                   join ad in _db.Admission on x.AdmissionId equals ad.AdmissionId
                                   where x.DischargeSummaryId == id && x.HospitalId == c.HospitalId && x.IsSigned && x.PdfBlobKey != null
                                   select new { x.PdfBlobKey, x.PatientId, ad.PrimaryDoctorId }).AsNoTracking().FirstOrDefaultAsync(ct);
                    if (s == null || !c.Scopes.AllowsDoctor(s.PrimaryDoctorId)) break;
                    url = await _blobs.RefreshUrlAsync(_config["BlobStorage:DischargeSummaryContainer"] ?? "", s.PdfBlobKey!, null, ct);
                    fileName = "Discharge letter.pdf"; patientId = s.PatientId;
                    break;
                }
                case "ad" when c.Scopes.Discharge:
                {
                    var d = await (from x in _db.AdmissionDocument
                                   join ad in _db.Admission on x.AdmissionId equals ad.AdmissionId
                                   where x.DocumentId == id && x.HospitalId == c.HospitalId && x.DocumentName.ToLower().Contains("discharge")
                                   select new { x.DocumentId, x.StorageUrl, x.DocumentName, ad.PatientId, ad.PrimaryDoctorId }).AsNoTracking().FirstOrDefaultAsync(ct);
                    if (d == null || !c.Scopes.AllowsDoctor(d.PrimaryDoctorId)) break;
                    url = await _blobs.RefreshUrlAsync(_config["BlobStorage:AdmissionDocumentsContainer"] ?? "", $"{d.DocumentId}_", d.StorageUrl, ct);
                    fileName = d.DocumentName; patientId = d.PatientId;
                    break;
                }
            }
            if (string.IsNullOrEmpty(url))
            {
                await LogAsync(patientId, 0, "refused", "document not available: " + parts[0]);
                return NotFound(new { message = "This document isn't available to this app." });
            }
            await LogAsync(patientId, 1, "done", "downloaded " + (parts[0] == "rx" ? "prescription" : "discharge letter"));
            return Ok(new { url, fileName });
        }

        // ───────────────────────────── Records for market research ─────────────────────────────

        /// <summary>
        /// OPD visits changed since a time (by status change), oldest first, 500 a page, each with only the fields the key's
        /// OPD choices allow. "more" says another page follows; pass the last item's updatedAt as since.
        /// </summary>
        [HttpGet("opd")]
        [LinkAction("opd.pull")]
        public async Task<IActionResult> Opd([FromQuery] DateTime? since, CancellationToken ct)
        {
            var c = Ctx;
            var s = c.Scopes;
            var from = since ?? DateTime.MinValue;
            var floor = s.RecordsFrom ?? DateTime.MinValue;
            var q = _db.Appointments.AsNoTracking().Where(a => a.HospitalId == c.HospitalId && a.ApptDate >= floor && a.LastStatusCodeAt > from);
            if (s.DoctorIds.Count > 0) q = q.Where(a => s.DoctorIds.Contains(a.DoctorId));
            var appts = await q.OrderBy(a => a.LastStatusCodeAt).ThenBy(a => a.ApptId).Take(PageSize + 1).ToListAsync(ct);
            var more = appts.Count > PageSize;
            if (more) appts = appts.Take(PageSize).ToList();

            var pids = appts.Where(a => a.PatientId != null).Select(a => a.PatientId!).Distinct().ToList();
            var patients = await _db.PatientRegistrations.AsNoTracking().Where(p => p.HospitalId == c.HospitalId && p.PatientId != null && pids.Contains(p.PatientId))
                .ToListAsync(ct);
            var byPid = patients.GroupBy(p => p.PatientId!).ToDictionary(g => g.Key, g => g.OrderByDescending(p => p.RegisteredAt).First());
            var refIds = appts.Where(a => a.ReferredByReferrerId != null).Select(a => a.ReferredByReferrerId!.Value).Distinct().ToList();
            var referrers = await _db.Referrers.AsNoTracking().Where(r => refIds.Contains(r.ReferrerId)).ToDictionaryAsync(r => r.ReferrerId, r => new { r.ReferrerName, r.ReferrerType }, ct);
            var doctors = (await DoctorsAsync()).ToDictionary(d => d.Id, d => d.Name);

            Dictionary<Guid, string?> diagnoses = new();
            if (s.Opd.Problem)
            {
                var apptIds = appts.Select(a => a.ApptId).ToList();
                diagnoses = (await _db.Prescription.AsNoTracking().Where(p => apptIds.Contains(p.ApptId)).Select(p => new { p.ApptId, p.Diagnosis, p.ChiefComplaint }).ToListAsync(ct))
                    .GroupBy(p => p.ApptId).ToDictionary(g => g.Key, g => g.Select(p => p.Diagnosis ?? p.ChiefComplaint).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)));
            }
            Dictionary<string, decimal> paid = new();
            if (s.Opd.Amount && pids.Count > 0)
            {
                // Invoices of the visit's patient on the visit day that belong to no admission: the OPD bill.
                var days = appts.Select(a => a.ApptDate.Date).Distinct().ToList();
                var minDay = days.Count > 0 ? days.Min() : DateTime.MinValue;
                var admEnc = _db.Admission.Where(ad => ad.HospitalId == c.HospitalId && ad.EncounterId != null).Select(ad => ad.EncounterId!.Value);
                var inv = await _db.BillingInvoice.AsNoTracking()
                    .Where(i => i.HospitalId == c.HospitalId && i.PatientId != null && pids.Contains(i.PatientId) && i.InvoiceDate >= minDay && i.CancelledAt == null && !admEnc.Contains(i.EncounterId))
                    .Select(i => new { i.PatientId, i.InvoiceDate, i.NetAmount }).ToListAsync(ct);
                paid = inv.GroupBy(i => i.PatientId + "|" + i.InvoiceDate.Date.ToString("yyyy-MM-dd")).ToDictionary(g => g.Key, g => g.Sum(i => i.NetAmount ?? 0));
            }

            var items = appts.Select(a =>
            {
                byPid.TryGetValue(a.PatientId ?? "", out var p);
                var r = a.ReferredByReferrerId != null && referrers.TryGetValue(a.ReferredByReferrerId.Value, out var rr) ? rr : null;
                return new Dictionary<string, object?>
                {
                    ["id"] = a.ApptId, ["patientId"] = a.PatientId, ["date"] = a.ApptDate.ToString("yyyy-MM-dd"), ["status"] = a.CurrentStatusCode,
                    ["type"] = a.AppointmentType, ["doctorId"] = a.DoctorId, ["doctorName"] = doctors.TryGetValue(a.DoctorId, out var dn) ? dn : null,
                    ["bookingSource"] = a.BookingSource, ["utmCampaign"] = a.BookingUtmCampaign,
                    ["referrer"] = r == null ? null : new { name = r.ReferrerName, type = r.ReferrerType },
                    ["marketingConsent"] = p?.MarketingConsent ?? false, ["updatedAt"] = a.LastStatusCodeAt,
                    ["contact"] = s.Opd.Contact && p != null ? new { name = p.FullName, mobile = p.Mobile } : null,
                    ["address"] = s.Opd.Address && p != null ? Address(p) : null,
                    ["ageSex"] = s.Opd.AgeSex && p != null ? new { age = p.Age, ageUnit = p.AgeUnit, sex = p.Sex } : null,
                    ["problem"] = s.Opd.Problem ? new { reason = a.Reason, diagnosis = diagnoses.TryGetValue(a.ApptId, out var dg) ? dg : null } : null,
                    ["amountPaid"] = s.Opd.Amount && paid.TryGetValue(a.PatientId + "|" + a.ApptDate.ToString("yyyy-MM-dd"), out var amt) ? amt : null,
                };
            }).ToList();
            await LogAsync(null, items.Count, "done", $"OPD records since {from:yyyy-MM-dd HH:mm}");
            return Ok(new { items, more });
        }

        private static object Address(PatientRegistration p) => new
        {
            line = string.Join(", ", new[] { p.FlatHouse, p.Street, p.AddressLine }.Where(x => !string.IsNullOrWhiteSpace(x))),
            block = p.Block, district = p.District, city = p.City, state = p.State, pincode = p.Pincode,
        };

        /// <summary>Admissions changed since a time, oldest first, 500 a page, with only the fields the key's IPD choices allow.</summary>
        [HttpGet("ipd")]
        [LinkAction("ipd.pull")]
        public async Task<IActionResult> Ipd([FromQuery] DateTime? since, CancellationToken ct)
        {
            var c = Ctx;
            var s = c.Scopes;
            var from = since ?? DateTime.MinValue;
            var floor = s.RecordsFrom ?? DateTime.MinValue;
            var q = _db.Admission.AsNoTracking().Where(a => a.HospitalId == c.HospitalId && a.AdmittedAt >= floor && a.UpdatedAt > from);
            if (s.DoctorIds.Count > 0) q = q.Where(a => a.PrimaryDoctorId != null && s.DoctorIds.Contains(a.PrimaryDoctorId.Value));
            var rows = await q.OrderBy(a => a.UpdatedAt).ThenBy(a => a.AdmissionId).Take(PageSize + 1).ToListAsync(ct);
            var more = rows.Count > PageSize;
            if (more) rows = rows.Take(PageSize).ToList();

            var pids = rows.Select(a => a.PatientId).Distinct().ToList();
            var patients = await _db.PatientRegistrations.AsNoTracking().Where(p => p.HospitalId == c.HospitalId && p.PatientId != null && pids.Contains(p.PatientId)).ToListAsync(ct);
            var byPid = patients.GroupBy(p => p.PatientId!).ToDictionary(g => g.Key, g => g.OrderByDescending(p => p.RegisteredAt).First());
            var doctors = (await DoctorsAsync()).ToDictionary(d => d.Id, d => d.Name);
            var ids = rows.Select(a => a.AdmissionId).ToList();

            Dictionary<Guid, string?> finalDx = new();
            if (s.Ipd.Diagnosis)
                finalDx = (await _db.DischargeSummary.AsNoTracking().Where(d => ids.Contains(d.AdmissionId)).Select(d => new { d.AdmissionId, d.FinalDiagnosis }).ToListAsync(ct))
                    .GroupBy(d => d.AdmissionId).ToDictionary(g => g.Key, g => g.Select(d => d.FinalDiagnosis).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)));
            Dictionary<Guid, decimal> bills = new();
            if (s.Ipd.Bill)
            {
                var enc = rows.Where(a => a.EncounterId != null).ToDictionary(a => a.EncounterId!.Value, a => a.AdmissionId);
                var encIds = enc.Keys.ToList();
                bills = (await _db.BillingInvoice.AsNoTracking().Where(i => encIds.Contains(i.EncounterId) && i.CancelledAt == null).Select(i => new { i.EncounterId, i.NetAmount }).ToListAsync(ct))
                    .GroupBy(i => enc[i.EncounterId]).ToDictionary(g => g.Key, g => g.Sum(i => i.NetAmount ?? 0));
            }
            Dictionary<Guid, string?> payers = new();
            if (s.Ipd.Insurance)
                payers = (await _db.AdmissionCoverage.AsNoTracking().Where(cv => ids.Contains(cv.AdmissionId)).Select(cv => new { cv.AdmissionId, cv.PayerName }).ToListAsync(ct))
                    .GroupBy(cv => cv.AdmissionId).ToDictionary(g => g.Key, g => g.Select(cv => cv.PayerName).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)));

            var items = rows.Select(a =>
            {
                byPid.TryGetValue(a.PatientId, out var p);
                var end = a.DischargedAt ?? DateTime.UtcNow;
                return new Dictionary<string, object?>
                {
                    ["id"] = a.AdmissionId, ["admissionNo"] = a.AdmissionNo, ["patientId"] = a.PatientId, ["admittedAt"] = a.AdmittedAt, ["dischargedAt"] = a.DischargedAt,
                    ["status"] = a.StatusCode, ["type"] = a.AdmissionType, ["doctorId"] = a.PrimaryDoctorId,
                    ["doctorName"] = a.PrimaryDoctorId != null && doctors.TryGetValue(a.PrimaryDoctorId.Value, out var dn) ? dn : null,
                    ["referralSource"] = a.ReferralSource, ["referralName"] = a.ReferralName, ["referringFacility"] = a.ReferringFacilityName,
                    ["procedure"] = a.OtPlanProcedureNameSnapshot ?? a.PackageTypeNameSnapshot, ["daysStayed"] = Math.Max(0, (int)Math.Ceiling((end - a.AdmittedAt).TotalDays)),
                    ["marketingConsent"] = p?.MarketingConsent ?? false, ["updatedAt"] = a.UpdatedAt,
                    ["contact"] = s.Ipd.Contact && p != null ? new { name = p.FullName, mobile = p.Mobile } : null,
                    ["address"] = s.Ipd.Address && p != null ? Address(p) : null,
                    ["ageSex"] = s.Ipd.AgeSex && p != null ? new { age = p.Age, ageUnit = p.AgeUnit, sex = p.Sex } : null,
                    ["diagnosis"] = s.Ipd.Diagnosis ? new { admitting = a.Diagnosis ?? a.AdmissionReason, final = finalDx.TryGetValue(a.AdmissionId, out var fd) ? fd : null } : null,
                    ["billAmount"] = s.Ipd.Bill && bills.TryGetValue(a.AdmissionId, out var b) ? b : null,
                    ["payer"] = s.Ipd.Insurance ? new { type = a.PayerType, name = payers.TryGetValue(a.AdmissionId, out var pn) ? pn : null } : null,
                };
            }).ToList();
            await LogAsync(null, items.Count, "done", $"IPD records since {from:yyyy-MM-dd HH:mm}");
            return Ok(new { items, more });
        }
    }
}
