using System;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.CommonTests
{
    /// <summary>Every GPS position must reach SQL Server with the 6 decimal places its column holds.</summary>
    [TestFixture]
    public class LocationPrecisionTests
    {
        [TestCase(typeof(Hospital), nameof(Hospital.Latitude))]
        [TestCase(typeof(Hospital), nameof(Hospital.Longitude))]
        [TestCase(typeof(LabConfiguration), nameof(LabConfiguration.Latitude))]
        [TestCase(typeof(LabConfiguration), nameof(LabConfiguration.Longitude))]
        [TestCase(typeof(AppointmentToken), nameof(AppointmentToken.ArrivalLatitude))]
        [TestCase(typeof(AppointmentToken), nameof(AppointmentToken.ArrivalLongitude))]
        [TestCase(typeof(HospitalEmergencySetting), nameof(HospitalEmergencySetting.Latitude))]
        [TestCase(typeof(HospitalEmergencySetting), nameof(HospitalEmergencySetting.Longitude))]
        [TestCase(typeof(PatientAppProfile), nameof(PatientAppProfile.HomeLatitude))]
        [TestCase(typeof(PatientAppProfile), nameof(PatientAppProfile.HomeLongitude))]
        public void SqlServerColumnKeepsSixDecimals(Type entity, string property)
        {
            // The SQL Server provider is needed for column types; building the model opens no connection.
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer("Server=unused;Database=unused").Options;
            using var context = new AppDbContext(options);

            var columnType = context.Model.FindEntityType(entity)!.FindProperty(property)!.GetColumnType();

            Assert.That(columnType, Is.EqualTo("decimal(9,6)"));
        }
    }
}
