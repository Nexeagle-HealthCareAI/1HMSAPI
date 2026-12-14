using EasyHMSAPI.Data.Constants;
using EasyHMSAPI.Domain.Context;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Services
{
    /// <summary>
    /// The one way to read an OPD visit's consultation billing: only live (not voided) consultation lines count, and money paid is
    /// payments minus refunds. After a refund the board, the consult timeline and the billing call must all give the same answer
    /// (appointment standardisation step 4a, findings F-03 and the board's "Paid" badge).
    /// </summary>
    public static class ConsultBillingNetting
    {
        public const string ConsultCategory = "CONSULT";

        /// <summary>Amount of each encounter's live consultation line(s). A voided line is not counted.</summary>
        public static async Task<Dictionary<Guid, decimal>> LiveConsultAmountsAsync(AppDbContext context, List<Guid> encounterIds, CancellationToken ct)
        {
            if (encounterIds.Count == 0) return new Dictionary<Guid, decimal>();
            return await context.BillingChargeEvent.AsNoTracking()
                .Where(c => encounterIds.Contains(c.EncounterId)
                         && c.CategoryCode == ConsultCategory
                         && c.StatusCode != BillingConstants.ChargeEventStatus.Void)
                .GroupBy(c => c.EncounterId)
                .Select(g => new { EncounterId = g.Key, Amount = g.Sum(x => x.NetAmount) })
                .ToDictionaryAsync(x => x.EncounterId, x => x.Amount, ct);
        }

        /// <summary>
        /// Money still held per encounter: payments minus refunds (never below zero), and the receipt number of the latest payment.
        /// </summary>
        public static async Task<(Dictionary<Guid, decimal> NetPaid, Dictionary<Guid, string?> LatestReceipt)> NetPaidAsync(
            AppDbContext context, List<Guid> encounterIds, CancellationToken ct)
        {
            var netPaid = new Dictionary<Guid, decimal>();
            var receipts = new Dictionary<Guid, string?>();
            if (encounterIds.Count == 0) return (netPaid, receipts);

            var rows = await context.BillingPayment.AsNoTracking()
                .Where(p => encounterIds.Contains(p.EncounterId)
                         && (p.PaymentType == BillingConstants.PaymentType.Payment || p.PaymentType == BillingConstants.PaymentType.Refund))
                .Select(p => new { p.EncounterId, p.PaymentType, p.Amount, p.ReceiptNo, p.PaidAt })
                .ToListAsync(ct);

            foreach (var g in rows.GroupBy(r => r.EncounterId))
            {
                var paid = g.Where(r => r.PaymentType == BillingConstants.PaymentType.Payment).Sum(r => r.Amount);
                var refunded = g.Where(r => r.PaymentType == BillingConstants.PaymentType.Refund).Sum(r => r.Amount);
                netPaid[g.Key] = Math.Max(0m, paid - refunded);
                receipts[g.Key] = g.Where(r => r.PaymentType == BillingConstants.PaymentType.Payment)
                    .OrderByDescending(r => r.PaidAt).Select(r => r.ReceiptNo).FirstOrDefault();
            }
            return (netPaid, receipts);
        }

        /// <summary>Paid means the money still held covers the live consultation line.</summary>
        public static bool IsPaid(decimal liveAmount, decimal netPaid) => liveAmount > 0 && netPaid >= liveAmount;
    }
}
