using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Data.Constants;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    public class FinalizeBillingHandler : IRequestHandler<FinalizeBillingRequestModel, FinalizeBillingResponseModel>
    {
        private readonly AppDbContext _context;

        public FinalizeBillingHandler(AppDbContext context)
        {
            _context = context;
        }

        public async Task<FinalizeBillingResponseModel> Handle(FinalizeBillingRequestModel request, CancellationToken cancellationToken)
        {
            try
            {
                var action = (request.Type ?? string.Empty).Trim().ToLowerInvariant();
                if (action != BillingConstants.BillingActionType.Finalize && action != BillingConstants.BillingActionType.Reopen)
                {
                    return new FinalizeBillingResponseModel
                    {
                        Success = false,
                        Message = "Invalid type. Must be 'finalize' or 'reopen'."
                    };
                }

                var encounter = await _context.Encounter
                    .Where(e => e.EncounterId == request.EncounterId && e.HospitalId == request.HospitalId)
                    .FirstOrDefaultAsync(cancellationToken);

                if (encounter == null)
                {
                    return new FinalizeBillingResponseModel
                    {
                        Success = false,
                        Message = "Encounter not found."
                    };
                }

                // encounter above is already HospitalId-scoped, so an invoice found by its
                // EncounterId can only ever belong to this hospital in practice -- this filter is
                // defense-in-depth/consistency with the other billing handlers, not closing a
                // reachable gap on its own.
                var billingInvoice = await _context.BillingInvoice
                    .Where(bi => bi.EncounterId == request.EncounterId && bi.HospitalId == request.HospitalId)
                    .FirstOrDefaultAsync(cancellationToken);

                if (billingInvoice == null)
                {
                    return new FinalizeBillingResponseModel
                    {
                        Success = false,
                        Message = "Billing invoice not found."
                    };
                }

                if (action == BillingConstants.BillingActionType.Finalize)
                {
                    if (billingInvoice.StatusCode == BillingConstants.InvoiceStatus.Finalized)
                    {
                        return new FinalizeBillingResponseModel
                        {
                            Success = false,
                            Message = "Bill is already finalized."
                        };
                    }

                    // Discount-approval gating removed — finalize is no longer blocked by any
                    // pending discount approvals (historical or otherwise).
                    encounter.StatusCode = BillingConstants.EncounterStatus.Finalized;
                    encounter.UpdatedAt = DateTime.UtcNow;
                    encounter.UpdatedBy = request.LoggedInUserName;
                    _context.Encounter.Update(encounter);

                    billingInvoice.StatusCode = BillingConstants.InvoiceStatus.Finalized;
                    billingInvoice.FinalizedAt = DateTime.UtcNow;
                    billingInvoice.FinalizedBy = request.LoggedInUserName;
                    billingInvoice.UpdatedAt = DateTime.UtcNow;
                    billingInvoice.UpdatedBy = request.LoggedInUserName;
                    _context.BillingInvoice.Update(billingInvoice);

                    var chargeEventIds = await _context.BillingInvoiceChargeEvent
                        .Where(bice => bice.InvoiceId == billingInvoice.InvoiceId)
                        .Select(bice => bice.ChargeEventId)
                        .ToListAsync(cancellationToken);

                    var chargeEvents = await _context.BillingChargeEvent
                        .Where(bce => chargeEventIds.Contains(bce.ChargeEventId))
                        .ToListAsync(cancellationToken);

                    foreach (var chargeEvent in chargeEvents)
                    {
                        chargeEvent.StatusCode = BillingConstants.ChargeEventStatus.Invoiced;
                        chargeEvent.UpdatedAt = DateTime.UtcNow;
                        chargeEvent.UpdatedBy = request.LoggedInUserName;
                        _context.BillingChargeEvent.Update(chargeEvent);
                    }

                    await MarkStayBilledAsync(encounter.EncounterId, request.HospitalId, request.LoggedInUserName, cancellationToken);

                    await _context.SaveChangesAsync(cancellationToken);

                    return new FinalizeBillingResponseModel
                    {
                        Success = true,
                        Message = "Bill finalized successfully."
                    };
                }
                else
                {
                    if (billingInvoice.StatusCode != BillingConstants.InvoiceStatus.Finalized)
                    {
                        return new FinalizeBillingResponseModel
                        {
                            Success = false,
                            Message = "Bill is not finalized, cannot reopen."
                        };
                    }

                    if (string.IsNullOrEmpty(request.Reason))
                    {
                        return new FinalizeBillingResponseModel
                        {
                            Success = false,
                            Message = "Reason is required to reopen the bill."
                        };
                    }

                    encounter.StatusCode = BillingConstants.EncounterStatus.Open;
                    encounter.UpdatedAt = DateTime.UtcNow;
                    encounter.UpdatedBy = request.LoggedInUserName;
                    _context.Encounter.Update(encounter);

                    billingInvoice.StatusCode = BillingConstants.InvoiceStatus.Draft;
                    billingInvoice.IsReopened = true;
                    billingInvoice.ReopenedReason = request.Reason;
                    billingInvoice.UpdatedAt = DateTime.UtcNow;
                    billingInvoice.UpdatedBy = request.LoggedInUserName;
                    _context.BillingInvoice.Update(billingInvoice);

                    var chargeEventIds = await _context.BillingInvoiceChargeEvent
                        .Where(bice => bice.InvoiceId == billingInvoice.InvoiceId)
                        .Select(bice => bice.ChargeEventId)
                        .ToListAsync(cancellationToken);

                    var chargeEvents = await _context.BillingChargeEvent
                        .Where(bce => chargeEventIds.Contains(bce.ChargeEventId))
                        .ToListAsync(cancellationToken);

                    foreach (var chargeEvent in chargeEvents)
                    {
                        chargeEvent.StatusCode = BillingConstants.ChargeEventStatus.Posted;
                        chargeEvent.UpdatedAt = DateTime.UtcNow;
                        chargeEvent.UpdatedBy = request.LoggedInUserName;
                        _context.BillingChargeEvent.Update(chargeEvent);
                    }

                    await UnmarkStayBilledAsync(encounter.EncounterId, request.HospitalId, request.LoggedInUserName, request.Reason, cancellationToken);

                    await _context.SaveChangesAsync(cancellationToken);

                    return new FinalizeBillingResponseModel
                    {
                        Success = true,
                        Message = "Bill reopened successfully."
                    };
                }
            }
            catch (Exception)
            {
                return new FinalizeBillingResponseModel
                {
                    Success = false,
                    Message = "Error finalizing billing."
                };
            }
        }
    
        // An admission's own billing visit (Admission.EncounterId) is its final bill. Finalising
        // it once the discharge summary is signed moves the stay to DISCHARGE_BILLED, so the
        // workspace shows "Final bill done" and the roster "Bill settled" without a separate
        // step. An interim bill locked mid-stay (summary not signed yet) changes nothing.
        private async Task MarkStayBilledAsync(Guid encounterId, Guid hospitalId, string? user, CancellationToken ct)
        {
            var admission = await _context.Admission
                .FirstOrDefaultAsync(a => a.EncounterId == encounterId && a.HospitalId == hospitalId, ct);
            if (admission == null) return;
            if (admission.StatusCode != IpdConstants.AdmissionStatus.Admitted &&
                admission.StatusCode != IpdConstants.AdmissionStatus.DischargeInitiated) return;

            var signed = await _context.DischargeSummary
                .AnyAsync(d => d.AdmissionId == admission.AdmissionId && d.HospitalId == hospitalId && d.IsSigned, ct);
            if (!signed) return;

            SetStatus(admission, IpdConstants.AdmissionStatus.DischargeBilled, user, "Final bill finalized");
        }

        // Reopening that final bill puts the stay back to "discharge started".
        private async Task UnmarkStayBilledAsync(Guid encounterId, Guid hospitalId, string? user, string? reason, CancellationToken ct)
        {
            var admission = await _context.Admission
                .FirstOrDefaultAsync(a => a.EncounterId == encounterId && a.HospitalId == hospitalId, ct);
            if (admission == null || admission.StatusCode != IpdConstants.AdmissionStatus.DischargeBilled) return;
            SetStatus(admission, IpdConstants.AdmissionStatus.DischargeInitiated, user,
                string.IsNullOrWhiteSpace(reason) ? "Final bill reopened" : $"Final bill reopened: {reason.Trim()}");
        }

        private void SetStatus(Admission admission, string to, string? user, string reason)
        {
            var now = DateTime.UtcNow;
            _context.AdmissionStatusHistory.Add(new AdmissionStatusHistory
            {
                HistoryId = Guid.NewGuid(),
                HospitalId = admission.HospitalId,
                AdmissionId = admission.AdmissionId,
                FromStatus = admission.StatusCode,
                ToStatus = to,
                ChangedAt = now,
                ChangedBy = user,
                Reason = reason,
            });
            admission.StatusCode = to;
            admission.UpdatedAt = now;
            admission.UpdatedBy = user;
        }
    }
}
