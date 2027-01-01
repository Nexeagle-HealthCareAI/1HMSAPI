using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using EasyHMSAPI.Api.Common;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using EasyHMSAPI.UnitTests.TestUtils;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Caching.Memory;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.CommonTests
{
    [TestFixture]
    public class RoleFreeLoginFilterTests
    {
        private AppDbContext _context = null!;

        [SetUp] public void SetUp() => _context = InMemoryDbContextFactory.CreateContext();
        [TearDown] public void TearDown() { InMemoryDbContextFactory.Destroy(_context); _context.Dispose(); }

        private Task<bool> Blocked(Guid user) =>
            new RoleFreeLoginFilter(_context, new MemoryCache(new MemoryCacheOptions())).IsRoleFreeMemberAsync(user);

        [Test]
        public async Task OnlyHospitalMembersWithoutAnyRole_AreHeldBack()
        {
            var hospital = Guid.NewGuid();
            Assert.That(await Blocked(HrAuthSeed.SeedMember(_context, hospital)), Is.True);
            Assert.That(await Blocked(HrAuthSeed.SeedMember(_context, hospital, "patients")), Is.False);
            // A patient, a contributor or someone still registering their hospital belongs to none.
            Assert.That(await Blocked(Guid.NewGuid()), Is.False);
        }

        /// <summary>The whole list, so nothing with patient data is opened to every login by accident.</summary>
        [Test]
        public void WhatEveryLoginMayUse_IsExactlyThis()
        {
            var open = typeof(RoleFreeLoginFilter).Assembly.GetTypes()
                .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    .Where(m => m.GetCustomAttributes<HttpMethodAttribute>().Any())
                    .Where(m => !t.GetCustomAttributes<AllowAnonymousAttribute>().Any() && !m.GetCustomAttributes<AllowAnonymousAttribute>().Any())
                    .Where(m => RoleFreeLoginFilter.IsOpen(t.GetCustomAttributes(true).Concat(m.GetCustomAttributes(true)).ToList()))
                    .Select(m => (Controller: t.Name.Replace("Controller", ""), m.Name)))
                .ToList();

            Assert.That(open.Select(o => o.Controller).Distinct(), Is.EquivalentTo(new[] { "AuthServices", "User", "Chat", "Translation", "Subscription", "Hospitals", "Hr" }));
            Assert.That(open.Where(o => o.Controller == "Hr").Select(o => o.Name), Is.EquivalentTo(new[] { "GetMyHr", "ApplyMyLeave", "CancelMyLeave" }));
            Assert.That(open.Count(o => o.Controller == "Subscription"), Is.EqualTo(1));
            Assert.That(open.Count(o => o.Controller == "Hospitals"), Is.EqualTo(3));
            Assert.That(open.Where(o => o.Controller == "Chat").Select(o => o.Name), Has.None.Contains("Patient"));
        }
    }
}
