using System;
using System.Linq;
using EasyHMSAPI.Application.Handlers.QueryHandlers;
using EasyHMSAPI.Domain.Entities;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.QueryHandlerTests
{
    [TestFixture]
    public class LicenseAlertCollectTests
    {
        [Test]
        public void EveryCertificateIsChecked_AndTheWindowDecidesWhatShows()
        {
            var today = new DateOnly(2026, 12, 5);
            var nurse = new HrEmployee { FirstName = "Rekha", LastName = "Kumari", Designation = "Staff Nurse" };
            var cred = new HrEmployeeCredential
            {
                HrEmployee = nurse, CouncilName = "Bihar Nurses Registration Council",
                LicenseValidUntil = today.AddDays(26), BlsExpiryDate = today.AddDays(15),
                AclsExpiryDate = today.AddDays(200), PalsExpiryDate = today.AddDays(-2),
            };

            var thirty = GetLicenseExpiryAlertsHandler.Collect(new[] { cred }, today, 30);
            var sixty = GetLicenseExpiryAlertsHandler.Collect(new[] { cred }, today, 60);

            Assert.That(thirty.Select(a => a.Alert.DocumentName), Is.EqualTo(new[] { "PALS Certification", "BLS Certification", "Bihar Nurses Registration Council Registration" }));
            Assert.That(thirty[0].Alert.Severity, Is.EqualTo("CRITICAL"), "an expired certificate is critical");
            Assert.That(sixty.Count, Is.EqualTo(3), "ACLS 200 days away is outside both windows");
        }
    }
}
