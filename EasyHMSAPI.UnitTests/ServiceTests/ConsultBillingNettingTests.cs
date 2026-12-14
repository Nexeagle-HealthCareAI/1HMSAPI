using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Data.Constants;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using EasyHMSAPI.UnitTests.TestUtils;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.ServiceTests
{
    // After a refund the appointment board must not read the visit as "Paid" (the shared rule for live consultation lines and net money paid).
    [TestFixture]
    public class ConsultBillingNettingTests
    {
        private AppDbContext _context = null!;
        private readonly Guid _hospital = Guid.NewGuid();

        [SetUp] public void SetUp() => _context = InMemoryDbContextFactory.CreateContext();

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_context);
            _context.Dispose();
        }

        private Guid AddEncounter()
        {
            var e = new Encounter { EncounterId = Guid.NewGuid(), HospitalId = _hospital, PatientId = "P1", SourceType = "Appointments", SourceId = Guid.NewGuid(), EncounterTypeCode = "OPD", StatusCode = "OPEN" };
            _context.Encounter.Add(e);
            _context.SaveChanges();
            return e.EncounterId;
        }

        private void Charge(Guid enc, decimal net, string status = "POSTED", string category = "CONSULT")
            => _context.BillingChargeEvent.Add(new BillingChargeEvent { ChargeEventId = Guid.NewGuid(), HospitalId = _hospital, EncounterId = enc, CategoryCode = category, DisplayName = "x", Qty = 1, UnitPrice = net, NetAmount = net, StatusCode = status });

        private void Pay(Guid enc, decimal amount, string type, string receipt, int minutesAgo = 0)
            => _context.BillingPayment.Add(new BillingPayment { PaymentId = Guid.NewGuid(), HospitalId = _hospital, EncounterId = enc, PatientId = "P1", PaymentType = type, PaymentMode = "CASH", Amount = amount, ReceiptNo = receipt, PaidAt = DateTime.UtcNow.AddMinutes(-minutesAgo) });

        [Test]
        public async Task ALiveConsultLine_IsCounted_AVoidedOneIsNot()
        {
            var enc = AddEncounter();
            Charge(enc, 800, status: "VOID");
            Charge(enc, 500);
            Charge(enc, 350, category: "LAB");
            await _context.SaveChangesAsync();

            var live = await ConsultBillingNetting.LiveConsultAmountsAsync(_context, new List<Guid> { enc }, CancellationToken.None);
            Assert.That(live[enc], Is.EqualTo(500m));
        }

        [Test]
        public async Task ARefundedVisit_ReadsAsUnpaid_AndHasNoReceipt()
        {
            var enc = AddEncounter();
            Pay(enc, 800, "PAYMENT", "R1", 10);
            Pay(enc, 800, "REFUND", "R2", 5);
            await _context.SaveChangesAsync();

            var (net, receipts) = await ConsultBillingNetting.NetPaidAsync(_context, new List<Guid> { enc }, CancellationToken.None);
            Assert.That(net[enc], Is.EqualTo(0m));
            Assert.That(ConsultBillingNetting.IsPaid(800m, net[enc]), Is.False);
        }

        [Test]
        public async Task APartialRefund_LeavesTheRest_AndPaidOnlyIfItStillCoversTheLine()
        {
            var enc = AddEncounter();
            Pay(enc, 800, "PAYMENT", "R1", 10);
            Pay(enc, 300, "REFUND", "R2", 5);
            await _context.SaveChangesAsync();

            var (net, _) = await ConsultBillingNetting.NetPaidAsync(_context, new List<Guid> { enc }, CancellationToken.None);
            Assert.That(net[enc], Is.EqualTo(500m));
            Assert.That(ConsultBillingNetting.IsPaid(500m, net[enc]), Is.True);   // the new, lower fee is covered
            Assert.That(ConsultBillingNetting.IsPaid(800m, net[enc]), Is.False);  // the old fee is not
        }

        [Test]
        public async Task TheReceiptShown_IsTheLatestPayment_NotTheRefund()
        {
            var enc = AddEncounter();
            Pay(enc, 800, "PAYMENT", "R1", 30);
            Pay(enc, 800, "REFUND", "R2", 20);
            Pay(enc, 500, "PAYMENT", "R3", 10);
            await _context.SaveChangesAsync();

            var (net, receipts) = await ConsultBillingNetting.NetPaidAsync(_context, new List<Guid> { enc }, CancellationToken.None);
            Assert.That(net[enc], Is.EqualTo(500m));
            Assert.That(receipts[enc], Is.EqualTo("R3"));
        }

        [Test]
        public async Task MoreRefundedThanPaid_NeverGoesBelowZero()
        {
            var enc = AddEncounter();
            Pay(enc, 100, "PAYMENT", "R1");
            Pay(enc, 400, "REFUND", "R2");
            await _context.SaveChangesAsync();
            var (net, _) = await ConsultBillingNetting.NetPaidAsync(_context, new List<Guid> { enc }, CancellationToken.None);
            Assert.That(net[enc], Is.EqualTo(0m));
        }

        [Test]
        public async Task AdvancesAndOtherEncounters_AreNotMixedIn()
        {
            var enc = AddEncounter();
            var other = AddEncounter();
            Pay(enc, 800, "PAYMENT", "R1");
            Pay(enc, 200, "ADVANCE", "A1");
            Pay(other, 999, "PAYMENT", "X1");
            await _context.SaveChangesAsync();
            var (net, _) = await ConsultBillingNetting.NetPaidAsync(_context, new List<Guid> { enc }, CancellationToken.None);
            Assert.That(net[enc], Is.EqualTo(800m));
            Assert.That(net.ContainsKey(other), Is.False);
        }

        [Test]
        public async Task EmptyList_GivesEmptyAnswers()
        {
            var live = await ConsultBillingNetting.LiveConsultAmountsAsync(_context, new List<Guid>(), CancellationToken.None);
            var (net, receipts) = await ConsultBillingNetting.NetPaidAsync(_context, new List<Guid>(), CancellationToken.None);
            Assert.That(live, Is.Empty);
            Assert.That(net, Is.Empty);
            Assert.That(receipts, Is.Empty);
        }
    }
}
