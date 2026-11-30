using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Services.Unclaimed
{
    /// <summary>
    /// One pass of the unclaimed-doctors job (every 5 minutes, UnclaimedDoctorsBackgroundService; switched on from the CMS Night Jobs
    /// panel, JobSettings row 'UnclaimedDoctors', off until the templates are approved in Meta):
    ///   requests    a clinic link with no reply in 30 minutes joins the staff queue; 30 minutes past the promise the patient is told it
    ///               is taking longer (with partner doctors); after 24 hours an unanswered request expires
    ///   follow-up   the evening-before reminder, "did you go" the next morning (one retry), the free follow-up reminder
    ///   clinics     the monthly summary to opted-in clinics; profiles flagged after 3 no-shows or 3 "not good" in 30 days
    ///   upkeep      profiles not rechecked for 120 days are unpublished; patient details are cleared after 12 months
    /// Each message is marked as handled whether or not WhatsApp accepted it, so nothing is sent twice.
    /// </summary>
    public interface IUnclaimedJobRunner
    {
        Task<JobResult> RunAsync(DateTime nowUtc, CancellationToken ct);
    }

    public class UnclaimedJobRunner : IUnclaimedJobRunner
    {
        private const int Batch = 500;
        private readonly AppDbContext _db;
        private readonly IWhatsAppMessagingService _whatsApp;
        private readonly ILogger<UnclaimedJobRunner> _logger;
        private readonly UnclaimedOptions _options;
        private readonly IDoctorDekhoRefresher? _refresher;
        private bool _pagesChanged;

        public UnclaimedJobRunner(AppDbContext db, IWhatsAppMessagingService whatsApp, IConfiguration config, ILogger<UnclaimedJobRunner> logger, IDoctorDekhoRefresher? refresher = null)
        {
            _refresher = refresher;
            _db = db;
            _whatsApp = whatsApp;
            _logger = logger;
            _options = UnclaimedOptions.From(config);
        }

        public async Task<JobResult> RunAsync(DateTime nowUtc, CancellationToken ct)
        {
            var result = new JobResult();
            await RequestTimersAsync(nowUtc, result, ct);
            await RemindersAsync(nowUtc, result, ct);
            await VisitChecksAsync(nowUtc, result, ct);
            await FollowUpRemindersAsync(nowUtc, result, ct);
            await MonthlySummariesAsync(nowUtc, result, ct);
            await ReviewFlagsAsync(nowUtc, result, ct);
            await UpkeepAsync(nowUtc, result, ct);
            await _db.SaveChangesAsync(ct);
            if (_pagesChanged && _refresher != null) await _refresher.RefreshUnclaimedAsync(ct);
            if (result.Sent + result.NotSent + result.Skipped + result.Changed > 0)
                _logger.LogInformation("Unclaimed doctors job: {Sent} sent, {NotSent} not sent, {Skipped} skipped, {Changed} changed",
                    result.Sent, result.NotSent, result.Skipped, result.Changed);
            return result;
        }

        private async Task SendAsync(string kind, AppointmentRequest r, DateTime nowUtc, JobResult result, CancellationToken ct)
        {
            if (await UnclaimedData.NotifyAsync(_db, _whatsApp, kind, r, _options.LinkSecret, nowUtc, ct)) result.Sent++;
            else result.NotSent++;
        }

        private async Task RequestTimersAsync(DateTime now, JobResult result, CancellationToken ct)
        {
            var linkCutoff = now - UnclaimedRules.LinkWait;
            var open = await _db.AppointmentRequests
                .Where(r => (r.Status == UnclaimedRules.New || r.Status == UnclaimedRules.Calling || r.Status == UnclaimedRules.Sent || r.Status == UnclaimedRules.Suggested)
                    && (r.DueAt <= now || (r.Route == UnclaimedRules.RouteLink && r.LinkSentAt <= linkCutoff && r.MovedToCallAt == null)))
                .OrderBy(r => r.DueAt).Take(Batch).ToListAsync(ct);
            foreach (var r in open)
            {
                if (UnclaimedRules.ShouldExpire(r, now))
                {
                    UnclaimedData.Move(_db, r, UnclaimedRules.Expired, UnclaimedRules.ActorSystem, null, "No answer from the clinic in 24 hours", now);
                    await SendAsync(UnclaimedMessages.Declined, r, now, result, ct);
                    result.Changed++;
                    continue;
                }
                if (UnclaimedRules.LinkTimedOut(r, now))
                {
                    r.MovedToCallAt = now;
                    if (r.Status == UnclaimedRules.Sent) UnclaimedData.Move(_db, r, UnclaimedRules.New, UnclaimedRules.ActorSystem, null, "No reply to the clinic link in 30 minutes: call the clinic", now);
                    result.Changed++;
                }
                if (UnclaimedRules.DelayNoticeDue(r, now))
                {
                    r.DelayNoticeSentAt = now;
                    // Not at night: a patient who asked after 6 pm was promised 10 am.
                    if (UnclaimedRules.InOfficeHours(now)) await SendAsync(UnclaimedMessages.Delayed, r, now, result, ct);
                    else result.Skipped++;
                }
            }
        }

        private async Task<Dictionary<Guid, string>> SchedulesAsync(IEnumerable<AppointmentRequest> list, CancellationToken ct)
        {
            var ids = list.Select(r => r.ChamberId).Distinct().ToList();
            return await _db.UnclaimedChambers.AsNoTracking().Where(c => ids.Contains(c.ChamberId)).ToDictionaryAsync(c => c.ChamberId, c => c.ScheduleJson, ct);
        }

        private async Task RemindersAsync(DateTime now, JobResult result, CancellationToken ct)
        {
            var today = UnclaimedRules.ToIst(now).Date;
            var tomorrow = today.AddDays(1);
            var due = await _db.AppointmentRequests
                .Where(r => r.Status == UnclaimedRules.Confirmed && r.ReminderSentAt == null && r.ConfirmedDate != null && r.ConfirmedDate <= tomorrow)
                .Take(Batch).ToListAsync(ct);
            var schedules = await SchedulesAsync(due, ct);
            foreach (var r in due)
            {
                var what = UnclaimedRules.ReminderDue(r, schedules.GetValueOrDefault(r.ChamberId), now);
                if (what == null) continue;
                r.ReminderSentAt = now;
                if (what == "send") await SendAsync(UnclaimedMessages.Reminder, r, now, result, ct);
                else result.Skipped++;
            }
        }

        private async Task VisitChecksAsync(DateTime now, JobResult result, CancellationToken ct)
        {
            var today = UnclaimedRules.ToIst(now).Date;
            var due = await _db.AppointmentRequests
                .Where(r => r.Status == UnclaimedRules.Confirmed && r.VisitOutcome == null && r.ConfirmedDate != null && r.ConfirmedDate < today && r.VisitCheckRetriedAt == null)
                .Take(Batch).ToListAsync(ct);
            foreach (var r in due)
            {
                switch (UnclaimedRules.VisitCheckDue(r, now))
                {
                    case "send":
                        r.VisitCheckSentAt = now;
                        await SendAsync(UnclaimedMessages.VisitCheck, r, now, result, ct);
                        break;
                    case "retry":
                        r.VisitCheckRetriedAt = now;
                        await SendAsync(UnclaimedMessages.VisitCheck, r, now, result, ct);
                        break;
                    case "staff":
                        // Too long ago to ask: staff see it under "No answer" in the Follow-ups tab.
                        r.VisitCheckSentAt = now;
                        r.VisitCheckRetriedAt = now;
                        result.Skipped++;
                        break;
                }
            }
        }

        private async Task FollowUpRemindersAsync(DateTime now, JobResult result, CancellationToken ct)
        {
            var soon = UnclaimedRules.ToIst(now).Date.AddDays(UnclaimedRules.FollowUpReminderDaysBefore);
            var due = await _db.AppointmentRequests
                .Where(r => r.Status == UnclaimedRules.Visited && r.FollowUpDueOn != null && r.FollowUpReminderSentAt == null && r.FollowUpDueOn <= soon)
                .Take(Batch).ToListAsync(ct);
            foreach (var r in due)
            {
                var what = UnclaimedRules.FollowUpReminderDue(r, now);
                if (what == null) continue;
                r.FollowUpReminderSentAt = now;
                if (what == "send") await SendAsync(UnclaimedMessages.FollowUpReminder, r, now, result, ct);
                else result.Skipped++;
            }
        }

        private async Task MonthlySummariesAsync(DateTime now, JobResult result, CancellationToken ct)
        {
            var clinics = await _db.UnclaimedClinics.Where(c => c.WhatsAppOptIn && c.WhatsAppOptedOutAt == null && c.Status == "active").ToListAsync(ct);
            var month = UnclaimedRules.SummaryMonth(now);
            var fromUtc = UnclaimedRules.FromIst(month);
            var toUtc = UnclaimedRules.FromIst(month.AddMonths(1));
            foreach (var c in clinics.Where(c => UnclaimedRules.MonthlySummaryDue(c, now)))
            {
                c.MonthlySummarySentAt = now;
                var counts = await (from r in _db.AppointmentRequests.AsNoTracking()
                                    join ch in _db.UnclaimedChambers.AsNoTracking() on r.ChamberId equals ch.ChamberId
                                    where ch.ClinicId == c.ClinicId && r.CreatedAt >= fromUtc && r.CreatedAt < toUtc
                                    select r.Status).ToListAsync(ct);
                // Nothing to report: no message, the clinic is not written to for nothing.
                if (counts.Count == 0) { result.Skipped++; continue; }
                var sent = await UnclaimedMessages.SendMonthlySummaryAsync(_whatsApp, c, month, counts.Count, counts.Count(s => s == UnclaimedRules.Visited));
                if (sent.Accepted) result.Sent++; else result.NotSent++;
            }
        }

        private async Task ReviewFlagsAsync(DateTime now, JobResult result, CancellationToken ct)
        {
            var since = now - UnclaimedRules.FlagWindow;
            var perClinic = await (from r in _db.AppointmentRequests.AsNoTracking()
                                   join ch in _db.UnclaimedChambers.AsNoTracking() on r.ChamberId equals ch.ChamberId
                                   where r.VisitAnsweredAt >= since
                                   group r by ch.ClinicId into g
                                   select new
                                   {
                                       ClinicId = g.Key,
                                       NoShows = g.Count(x => x.Status == UnclaimedRules.NoShow),
                                       NotGood = g.Count(x => x.FeedbackOverall == UnclaimedRules.NotGood),
                                   }).ToListAsync(ct);
            foreach (var p in perClinic)
            {
                var reason = UnclaimedRules.ReviewFlag(p.NoShows, p.NotGood);
                if (reason == null) continue;
                var doctorIds = await _db.UnclaimedChambers.AsNoTracking().Where(c => c.ClinicId == p.ClinicId).Select(c => c.DoctorId).ToListAsync(ct);
                foreach (var d in await _db.UnclaimedDoctors.Where(d => doctorIds.Contains(d.DoctorId) && d.ReviewFlaggedAt == null && d.Status == UnclaimedRules.DoctorPublished).ToListAsync(ct))
                {
                    d.ReviewFlaggedAt = now;
                    d.ReviewFlagReason = reason;
                    d.UpdatedAt = now;
                    result.Changed++;
                }
            }
        }

        private async Task UpkeepAsync(DateTime now, JobResult result, CancellationToken ct)
        {
            var unpublishCutoff = now - UnclaimedRules.UnpublishAfter;
            foreach (var d in await _db.UnclaimedDoctors.Where(d => d.Status == UnclaimedRules.DoctorPublished && (d.LastVerifiedAt == null || d.LastVerifiedAt < unpublishCutoff)).Take(Batch).ToListAsync(ct))
            {
                d.Status = UnclaimedRules.DoctorDelisted;
                d.DelistReason = "not_rechecked";
                d.UpdatedAt = now;
                d.UpdatedBy = "system";
                result.Changed++;
                _pagesChanged = true;
            }

            // Claims whose code was never entered lapse after a day.
            var claimCutoff = now - ClaimRules.ClaimLife;
            foreach (var c in await _db.DoctorClaims.Where(c => c.Status == ClaimRules.CodeSent && c.CreatedAt < claimCutoff).Take(Batch).ToListAsync(ct))
            {
                c.Status = ClaimRules.Expired;
                c.CodeHash = null;
                c.UpdatedAt = now;
                result.Changed++;
            }

            var keepCutoff = now - UnclaimedRules.KeepPatientDetails;
            foreach (var r in await _db.AppointmentRequests.Where(r => r.AnonymisedAt == null && r.CreatedAt < keepCutoff).Take(Batch).ToListAsync(ct))
            {
                UnclaimedRules.Anonymise(r, now);
                result.Changed++;
            }
            foreach (var c in await _db.HelpCalls.Where(c => c.AnonymisedAt == null && c.CreatedAt < keepCutoff).Take(Batch).ToListAsync(ct))
            {
                UnclaimedRules.Anonymise(c, now);
                result.Changed++;
            }
        }
    }
}
