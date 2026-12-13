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
    // Step 4a: after a refund the consultation must not read as "charged and paid" (finding F-03).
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

        // The billing call itself: after a refund and a void, it must charge again instead of answering "already charged, paid".
        [Test]
        public async Task CreateCharge_AfterARefundAndAVoid_PostsAFreshConsultation_NotAlreadyChargedAndPaid()
        {
            var user = TestDataFactory.SeedUser(_context);
            var doctor = TestDataFactory.SeedDoctor(_context, user);
            _context.UserProfiles.Add(new UserProfile { UserProfileID = Guid.NewGuid(), UserID = user.UserID, FullName = "Dr Tester", UserStatusId = 1 });
            var appt = new Appointment
            {
                ApptId = Guid.NewGuid(), HospitalId = _hospital, DoctorId = doctor.DoctorID, PatientId = "P1",
                ApptDate = DateTime.Today.AddDays(2), StartAt = DateTime.Today.AddDays(2).AddHours(10), EndAt = DateTime.Today.AddDays(2).AddHours(10).AddMinutes(10),
                CurrentStatusCode = "FUTURE", AppointmentType = "New",
            };
            _context.Appointments.Add(appt);
            _context.BillingPolicy.Add(new BillingPolicy { BillingPolicyId = Guid.NewGuid(), HospitalId = _hospital, OpdConsultTrigger = "AUTO" });
            _context.DoctorFees.Add(new DoctorFee { DoctorFeeId = Guid.NewGuid(), HospitalId = _hospital, DoctorId = doctor.DoctorID, FeeType = "OPD_CONSULT", Amount = 800, IsActive = true });
            await _context.SaveChangesAsync();
            var handler = new CreateChargeEventHandler(_context);
            var request = new CreateChargeEventRequestModel { PatientId = "P1", HospitalId = _hospital, EncounterType = "OPD", AppointmentId = appt.ApptId, LoggedInUserName = "test" };

            var first = await handler.Handle(request, CancellationToken.None);
            Assert.That(first.Data!.ConsultChargePosted, Is.True);

            // Paid, then rescheduled with a refund: the charge is voided and the money goes back.
            var enc = first.Data.EncounterId;
            Pay(enc, 800, "PAYMENT", "R1", 10);
            Pay(enc, 800, "REFUND", "R2", 5);
            var charge = await _context.BillingChargeEvent.SingleAsync(c => c.EncounterId == enc);
            charge.StatusCode = BillingConstants.ChargeEventStatus.Void;
            await _context.SaveChangesAsync();

            var again = await handler.Handle(request, CancellationToken.None);

            Assert.That(again.Data!.ConsultAlreadyCharged, Is.False, "a voided charge must not read as already charged");
            Assert.That(again.Data.ConsultChargePosted, Is.True);
            Assert.That(again.Data.ConsultPaid, Is.False);
            Assert.That(await _context.BillingChargeEvent.CountAsync(c => c.EncounterId == enc && c.StatusCode != BillingConstants.ChargeEventStatus.Void), Is.EqualTo(1));
        }

        [Test]
        public async Task CreateCharge_WhenStillPaid_StillSaysAlreadyChargedAndPaid()
        {
            var user = TestDataFactory.SeedUser(_context);
            var doctor = TestDataFactory.SeedDoctor(_context, user);
            _context.UserProfiles.Add(new UserProfile { UserProfileID = Guid.NewGuid(), UserID = user.UserID, FullName = "Dr Tester", UserStatusId = 1 });
            var appt = new Appointment { ApptId = Guid.NewGuid(), HospitalId = _hospital, DoctorId = doctor.DoctorID, PatientId = "P1", ApptDate = DateTime.Today.AddDays(2), StartAt = DateTime.Today.AddDays(2).AddHours(10), EndAt = DateTime.Today.AddDays(2).AddHours(10).AddMinutes(10), CurrentStatusCode = "FUTURE", AppointmentType = "New" };
            _context.Appointments.Add(appt);
            _context.BillingPolicy.Add(new BillingPolicy { BillingPolicyId = Guid.NewGuid(), HospitalId = _hospital, OpdConsultTrigger = "AUTO" });
            _context.DoctorFees.Add(new DoctorFee { DoctorFeeId = Guid.NewGuid(), HospitalId = _hospital, DoctorId = doctor.DoctorID, FeeType = "OPD_CONSULT", Amount = 800, IsActive = true });
            await _context.SaveChangesAsync();
            var handler = new CreateChargeEventHandler(_context);
            var request = new CreateChargeEventRequestModel { PatientId = "P1", HospitalId = _hospital, EncounterType = "OPD", AppointmentId = appt.ApptId, LoggedInUserName = "test" };

            var first = await handler.Handle(request, CancellationToken.None);
            Pay(first.Data!.EncounterId, 800, "PAYMENT", "R1");
            await _context.SaveChangesAsync();

            var again = await handler.Handle(request, CancellationToken.None);
            Assert.That(again.Data!.ConsultAlreadyCharged, Is.True);
            Assert.That(again.Data.ConsultPaid, Is.True);
            Assert.That(again.Data.ReceiptNo, Is.EqualTo("R1"));
        }
    }
}
