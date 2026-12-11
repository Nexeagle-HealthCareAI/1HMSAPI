using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    /// <summary>
    /// Claim numbers (D30): &lt;prefix&gt;-&lt;yy&gt;-&lt;mmdd in 3 base-32 characters&gt;&lt;serial in 6&gt;, e.g. NM-26-0SE000001, the first claim
    /// opened on 10 September 2026. Every number has the same length and sorts by date, then by issue order. The claim series
    /// never resets; numbers are never handed back. The prefix is a per-hospital setting, because payment notices and payer
    /// messages are matched on the claim number alone.
    /// </summary>
    public static class NhcxClaimNumbers
    {
        private const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUV";
        public const string ClaimSeries = "claim";

        public static string Encode(long n, int width)
        {
            var chars = new char[width];
            for (var i = width - 1; i >= 0; i--) { chars[i] = Alphabet[(int)(n % 32)]; n /= 32; }
            return new string(chars);
        }

        public static string Format(string prefix, DateTimeOffset localDate, long serial)
        {
            var p = string.IsNullOrWhiteSpace(prefix) ? "NM" : prefix.Trim().ToUpperInvariant();
            return $"{p}-{localDate:yy}-{Encode(localDate.Month * 100 + localDate.Day, 3)}{Encode(serial, 6)}";
        }

        /// <summary>Takes the next value of a series. Inside an open transaction it joins it, so a rolled-back write does not use up a number.</summary>
        public static async Task<long> NextAsync(AppDbContext db, string series, CancellationToken ct = default)
        {
            if (db.Database.IsRelational())
            {
                var values = await db.Database.SqlQueryRaw<long>(
                    @"MERGE dbo.NhcxCounter WITH (HOLDLOCK) AS t
                      USING (SELECT {0} AS Name) AS s ON t.Name = s.Name
                      WHEN MATCHED THEN UPDATE SET Value = t.Value + 1
                      WHEN NOT MATCHED THEN INSERT (Name, Value) VALUES (s.Name, 1)
                      OUTPUT inserted.Value AS Value;", series).ToListAsync(ct);
                return values.Single();
            }

            var row = await db.NhcxCounters.FirstOrDefaultAsync(c => c.Name == series, ct);
            if (row == null) { row = new NhcxCounter { Name = series, Value = 0 }; db.NhcxCounters.Add(row); }
            row.Value += 1;
            await db.SaveChangesAsync(ct);
            return row.Value;
        }

        public static async Task<string> NextClaimNoAsync(AppDbContext db, Guid hospitalId, DateTimeOffset now, CancellationToken ct = default)
        {
            var prefix = await db.NhcxFacilities.AsNoTracking().Where(f => f.HospitalId == hospitalId)
                .Select(f => f.ClaimPrefix).FirstOrDefaultAsync(ct) ?? "NM";
            var serial = await NextAsync(db, ClaimSeries, ct);
            var ist = now.ToOffset(TimeSpan.FromHours(5.5));
            return Format(prefix, ist, serial);
        }
    }
}
