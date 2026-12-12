using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Gateway;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Settings
{
    public sealed record NhcxParticipantCounts(int Active, int Government, int Private);

    public sealed record NhcxParticipantListItem(string Code, string Name, string Role, string Kind, string State, bool Active);

    public sealed record NhcxParticipantSummary(NhcxParticipantCounts Payers, NhcxParticipantCounts Tpas, DateTimeOffset? LastRefreshed,
        bool Stale, int WindowYears, IReadOnlyList<NhcxParticipantListItem> Rows);

    /// <summary>
    /// D32 participant master: every payer and TPA on the exchange, pulled from the registry's participant list (two calls per
    /// role, government then private) over the configured window, daily, on "Refresh now", and when a picker finds it empty
    /// or a day old. One failed call fails the whole refresh and changes nothing.
    /// </summary>
    public sealed class NhcxParticipantMaster
    {
        private static readonly string[] Roles = { "PAYER", "TPA" };
        private readonly AppDbContext _db;
        private readonly NhcxGateway _gateway;
        private readonly ILogger _logger;

        public NhcxParticipantMaster(AppDbContext db, NhcxGateway gateway, ILogger<NhcxParticipantMaster> logger)
        {
            _db = db;
            _gateway = gateway;
            _logger = logger;
        }

        /// <summary>Pulls the payer and TPA lists and upserts the master. Returns the counts for the flash.</summary>
        public async Task<(int Payers, int Tpas)> RefreshAsync(DateTimeOffset now, CancellationToken ct)
        {
            if (!_gateway.IsOpen) throw new NhcxSettingsException("NHCX is not set up on this server: " + _gateway.OpenError, 503);
            var asker = _gateway.Profiles!.Default;
            var to = now.ToOffset(TimeSpan.FromHours(5.5)).Date;
            var from = to.AddYears(-_gateway.Options.WindowYears);

            // Everything is fetched before anything is written: a half list would retire the missing kind.
            var listed = new Dictionary<string, (NhcxListedParticipant Row, string Role, string Kind)>(StringComparer.OrdinalIgnoreCase);
            foreach (var role in Roles)
            {
                foreach (var kind in new[] { "gov", "pvt" })
                {
                    var rows = await _gateway.Client!.FetchParticipantsAsync(asker, role, kind, from, to, ct);
                    foreach (var r in rows)
                        if (!listed.ContainsKey(r.Code)) listed[r.Code] = (r, role, kind); // a code under two roles keeps the first (PAYER, TPA)
                }
            }

            var stored = await _db.NhcxParticipants.ToListAsync(ct);
            var byCode = stored.GroupBy(p => p.Code, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            foreach (var (code, (row, role, kind)) in listed)
            {
                if (!byCode.TryGetValue(code, out var p))
                {
                    p = new NhcxParticipant { Code = code, FirstSeenAt = now };
                    _db.NhcxParticipants.Add(p);
                }
                p.Name = row.Name;
                p.Role = role;
                p.EntityType = kind;
                p.Address = row.Address;
                p.State = row.State;
                p.RawJson = row.Raw.ToJsonString();
                p.FetchedAt = now;
                p.Active = true;
            }
            foreach (var p in stored.Where(p => !listed.ContainsKey(p.Code)))
            {
                if (!Roles.Contains(p.Role)) _db.NhcxParticipants.Remove(p); // rows of another role left from an earlier build
                else p.Active = false;                                         // retired, kept: cases still name it
            }
            await _db.SaveChangesAsync(ct);

            var payers = listed.Values.Count(v => v.Role == "PAYER");
            var tpas = listed.Values.Count(v => v.Role == "TPA");
            _logger.LogInformation("NHCX participant list refreshed: {Payers} payers, {Tpas} TPAs (window {Years} years)", payers, tpas, _gateway.Options.WindowYears);
            return (payers, tpas);
        }

        /// <summary>For the payer pickers: refresh first when the master is empty or older than a day. A failure leaves what is there.</summary>
        public async Task EnsureFreshAsync(DateTimeOffset now, CancellationToken ct)
        {
            var last = await _db.NhcxParticipants.MaxAsync(p => (DateTimeOffset?)p.FetchedAt, ct);
            if (last != null && now - last.Value < TimeSpan.FromDays(1)) return;
            try { await RefreshAsync(now, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("NHCX participant list refresh failed: {Error}", ex.Message);
            }
        }

        /// <summary>Counts by role and kind, the last refresh, and up to 200 rows of one role narrowed by kind and a name or code fragment.</summary>
        public async Task<NhcxParticipantSummary> SummaryAsync(string? role, string? kind, string? search, DateTimeOffset now, CancellationToken ct)
        {
            var r = string.IsNullOrWhiteSpace(role) ? "PAYER" : role.Trim().ToUpperInvariant();
            if (!Roles.Contains(r)) throw new NhcxSettingsException("Choose a participant role: PAYER or TPA.");
            var active = await _db.NhcxParticipants.AsNoTracking().Where(p => p.Active)
                .GroupBy(p => new { p.Role, p.EntityType }).Select(g => new { g.Key.Role, g.Key.EntityType, N = g.Count() }).ToListAsync(ct);
            NhcxParticipantCounts Counts(string ro)
            {
                var gov = active.Where(a => a.Role == ro && a.EntityType == "gov").Sum(a => a.N);
                var pvt = active.Where(a => a.Role == ro && a.EntityType == "pvt").Sum(a => a.N);
                return new NhcxParticipantCounts(gov + pvt, gov, pvt);
            }
            var last = await _db.NhcxParticipants.MaxAsync(p => (DateTimeOffset?)p.FetchedAt, ct);

            var q = _db.NhcxParticipants.AsNoTracking().Where(p => p.Active && p.Role == r);
            var k = kind?.Trim().ToLowerInvariant();
            if (k is "gov" or "pvt") q = q.Where(p => p.EntityType == k);
            var s = search?.Trim();
            if (!string.IsNullOrEmpty(s))
            {
                var low = s.ToLower();
                q = q.Where(p => p.Name.ToLower().Contains(low) || p.Code.ToLower().Contains(low));
            }
            var rows = await q.OrderBy(p => p.Name).Take(200)
                .Select(p => new NhcxParticipantListItem(p.Code, p.Name, p.Role, p.EntityType, p.State, p.Active)).ToListAsync(ct);

            return new NhcxParticipantSummary(Counts("PAYER"), Counts("TPA"), last, last != null && now - last.Value > TimeSpan.FromDays(1),
                _gateway.Options.WindowYears, rows);
        }
    }
}
