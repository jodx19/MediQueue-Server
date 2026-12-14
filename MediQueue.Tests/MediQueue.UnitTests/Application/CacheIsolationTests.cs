using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutoMapper;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using MediatR;
using Moq;
using StackExchange.Redis;
using Xunit;
using MediQueue.Application;
using MediQueue.Application.Appointments.Commands;
using MediQueue.Application.Appointments.DTOs;
using MediQueue.Application.Appointments.EventHandlers;
using MediQueue.Application.Appointments.Queries;
using MediQueue.Application.Auth.Commands;
using MediQueue.Application.ClinicalVisits.Commands;
using MediQueue.Application.ClinicalVisits.DTOs;
using MediQueue.Application.ClinicalVisits.EventHandlers;
using MediQueue.Application.Common;
using MediQueue.Application.Common.Caching;
using MediQueue.Application.Doctors.Commands;
using MediQueue.Application.Doctors.DTOs;
using MediQueue.Application.Doctors.Queries;
using MediQueue.Application.Interfaces;
using MediQueue.Application.Patients.Commands;
using MediQueue.Application.Patients.DTOs;
using MediQueue.Application.Patients.Queries;
using MediQueue.Domain.Entities;
using MediQueue.Domain.Enums;
using MediQueue.Domain.Events;
using MediQueue.Domain.Interfaces;
using MediQueue.Domain.ValueObjects;
using MediQueue.Infrastructure;
using MediQueue.Infrastructure.Services;
using DomainPagedResult = MediQueue.Domain.Common.PagedResult<MediQueue.Domain.Entities.Patient>;

namespace MediQueue.UnitTests.Application;

public class CacheIsolationTests
{
    private static readonly Guid TenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TenantB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid SharedDoctorId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid OtherDoctorId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    // ══════════════════════════════════════════════════════════════════════════
    // 1. Key Format, Tenant Separation, Input Dimensions & Collision Safety
    // ══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void CacheKeys_ForTwoTenantsWithIdenticalInputs_AreAlwaysDistinct()
    {
        var date = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);
        const string gen = "gen1";

        TenantScopedCacheKeys.TryTodaysAppointments(TenantA, date, SharedDoctorId, gen, out var apptA).Should().BeTrue();
        TenantScopedCacheKeys.TryTodaysAppointments(TenantB, date, SharedDoctorId, gen, out var apptB).Should().BeTrue();
        apptA.Should().NotBe(apptB);

        TenantScopedCacheKeys.TryTodaysAppointments(TenantA, date, null, gen, out var apptAllA).Should().BeTrue();
        TenantScopedCacheKeys.TryTodaysAppointments(TenantB, date, null, gen, out var apptAllB).Should().BeTrue();
        apptAllA.Should().NotBe(apptAllB);

        TenantScopedCacheKeys.TryDoctorsBySpecialty(TenantA, MedicalSpecialty.Cardiology, 1, 10, gen, out var docA).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorsBySpecialty(TenantB, MedicalSpecialty.Cardiology, 1, 10, gen, out var docB).Should().BeTrue();
        docA.Should().NotBe(docB);

        TenantScopedCacheKeys.TryPatientSearch(TenantA, "Ahmed", 1, 20, gen, out var patA).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientSearch(TenantB, "Ahmed", 1, 20, gen, out var patB).Should().BeTrue();
        patA.Should().NotBe(patB);

        TenantScopedCacheKeys.TryDoctorAvailability(TenantA, SharedDoctorId, date, gen, gen, out var availA).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorAvailability(TenantB, SharedDoctorId, date, gen, gen, out var availB).Should().BeTrue();
        availA.Should().NotBe(availB);

        TenantScopedCacheKeys.TryPatientLoginAttempts(TenantA, "MRN-001", out var lockA).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientLoginAttempts(TenantB, "MRN-001", out var lockB).Should().BeTrue();
        lockA.Should().NotBe(lockB);

        // Generation keys themselves are also strictly tenant-scoped
        TenantScopedCacheKeys.TryTodaysAppointmentsGenerationKey(TenantA, out var gTodayA).Should().BeTrue();
        TenantScopedCacheKeys.TryTodaysAppointmentsGenerationKey(TenantB, out var gTodayB).Should().BeTrue();
        gTodayA.Should().NotBe(gTodayB);

        TenantScopedCacheKeys.TryDoctorsBySpecialtyGenerationKey(TenantA, out var gDocA).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorsBySpecialtyGenerationKey(TenantB, out var gDocB).Should().BeTrue();
        gDocA.Should().NotBe(gDocB);

        TenantScopedCacheKeys.TryPatientSearchGenerationKey(TenantA, out var gPatA).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientSearchGenerationKey(TenantB, out var gPatB).Should().BeTrue();
        gPatA.Should().NotBe(gPatB);

        TenantScopedCacheKeys.TryDoctorAvailabilityDoctorGenerationKey(TenantA, SharedDoctorId, out var gAvailDocA).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorAvailabilityDoctorGenerationKey(TenantB, SharedDoctorId, out var gAvailDocB).Should().BeTrue();
        gAvailDocA.Should().NotBe(gAvailDocB);

        TenantScopedCacheKeys.TryDoctorAvailabilityDateGenerationKey(TenantA, SharedDoctorId, date, out var gAvailDateA).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorAvailabilityDateGenerationKey(TenantB, SharedDoctorId, date, out var gAvailDateB).Should().BeTrue();
        gAvailDateA.Should().NotBe(gAvailDateB);
    }

    [Fact]
    public void CacheKeys_ForDifferentDimensionsWithinSameTenant_AreDistinct()
    {
        var day1 = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);
        var day2 = new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc);
        const string gen1 = "gen1";
        const string gen2 = "gen2";

        // Today's appointments: date, doctorId, & generation dimensions
        TenantScopedCacheKeys.TryTodaysAppointments(TenantA, day1, null, gen1, out var tDay1All).Should().BeTrue();
        TenantScopedCacheKeys.TryTodaysAppointments(TenantA, day1, null, gen2, out var tDay1AllGen2).Should().BeTrue();
        TenantScopedCacheKeys.TryTodaysAppointments(TenantA, day2, null, gen1, out var tDay2All).Should().BeTrue();
        TenantScopedCacheKeys.TryTodaysAppointments(TenantA, day1, SharedDoctorId, gen1, out var tDay1Doc1).Should().BeTrue();
        TenantScopedCacheKeys.TryTodaysAppointments(TenantA, day1, OtherDoctorId, gen1, out var tDay1Doc2).Should().BeTrue();
        TenantScopedCacheKeys.TryTodaysAppointments(TenantA, day1, Guid.Empty, gen1, out var tDay1EmptyDoc).Should().BeTrue();
        new[] { tDay1All, tDay1AllGen2, tDay2All, tDay1Doc1, tDay1Doc2, tDay1EmptyDoc }.Should().OnlyHaveUniqueItems();

        // Doctors by specialty: specialty, page, pageSize, & generation dimensions
        TenantScopedCacheKeys.TryDoctorsBySpecialty(TenantA, MedicalSpecialty.Cardiology, 1, 10, gen1, out var dCardP1S10).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorsBySpecialty(TenantA, MedicalSpecialty.Cardiology, 1, 10, gen2, out var dCardP1S10Gen2).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorsBySpecialty(TenantA, MedicalSpecialty.Dermatology, 1, 10, gen1, out var dDermP1S10).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorsBySpecialty(TenantA, MedicalSpecialty.Cardiology, 2, 10, gen1, out var dCardP2S10).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorsBySpecialty(TenantA, MedicalSpecialty.Cardiology, 1, 20, gen1, out var dCardP1S20).Should().BeTrue();
        new[] { dCardP1S10, dCardP1S10Gen2, dDermP1S10, dCardP2S10, dCardP1S20 }.Should().OnlyHaveUniqueItems();

        // Patient search: term, pagination, generation, internal whitespace, sentinel & delimiter safety
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "ahmed", 1, 20, gen1, out var pAhmedP1S20).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "ahmed", 1, 20, gen2, out var pAhmedP1S20Gen2).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "ali", 1, 20, gen1, out var pAliP1S20).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "ahmed", 2, 20, gen1, out var pAhmedP2S20).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "ahmed", 1, 10, gen1, out var pAhmedP1S10).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "a b", 1, 20, gen1, out var pSingleSpace).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "a  b", 1, 20, gen1, out var pDoubleSpace).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "", 1, 20, gen1, out var pEmpty).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "empty", 1, 20, gen1, out var pLiteralEmpty).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "ahmed:1:20", 2, 10, gen1, out var pDelimiterAttack).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "*", 1, 20, gen1, out var pWildcard).Should().BeTrue();
        new[]
        {
            pAhmedP1S20, pAhmedP1S20Gen2, pAliP1S20, pAhmedP2S20, pAhmedP1S10,
            pSingleSpace, pDoubleSpace, pEmpty, pLiteralEmpty,
            pDelimiterAttack, pWildcard
        }.Should().OnlyHaveUniqueItems();

        // No raw Redis glob characters leak into encoded keys
        pWildcard.Should().NotContain("*");
        pWildcard.Should().NotContain("?");
        pWildcard.Should().NotContain("[");
        pWildcard.Should().NotContain("]");

        // Doctor availability: doctorId, date, doctorGeneration, & dateGeneration dimensions
        TenantScopedCacheKeys.TryDoctorAvailability(TenantA, SharedDoctorId, day1, gen1, gen1, out var aDoc1D1).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorAvailability(TenantA, SharedDoctorId, day1, gen2, gen1, out var aDoc1D1DocGen2).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorAvailability(TenantA, SharedDoctorId, day1, gen1, gen2, out var aDoc1D1DateGen2).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorAvailability(TenantA, SharedDoctorId, day2, gen1, gen1, out var aDoc1D2).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorAvailability(TenantA, OtherDoctorId, day1, gen1, gen1, out var aDoc2D1).Should().BeTrue();
        new[] { aDoc1D1, aDoc1D1DocGen2, aDoc1D1DateGen2, aDoc1D2, aDoc2D1 }.Should().OnlyHaveUniqueItems();

        // Patient login attempts: MRN dimension
        TenantScopedCacheKeys.TryPatientLoginAttempts(TenantA, "MRN-001", out var lMrn1).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientLoginAttempts(TenantA, "MRN-002", out var lMrn2).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientLoginAttempts(TenantA, "MRN-001:extra", out var lMrnColon).Should().BeTrue();
        new[] { lMrn1, lMrn2, lMrnColon }.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void CacheKeys_NormalizeEquivalentInputsDeterministicallyAndCultureInvariantly()
    {
        const string gen = "gen1";

        // Search term casing/leading-trailing whitespace normalization
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "  Ahmed  ", 1, 20, gen, out var k1).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "ahmed", 1, 20, gen, out var k2).Should().BeTrue();
        k1.Should().Be(k2);

        TenantScopedCacheKeys.TryPatientSearch(TenantA, null, 1, 20, gen, out var e1).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "", 1, 20, gen, out var e2).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "   ", 1, 20, gen, out var e3).Should().BeTrue();
        e1.Should().Be(e2).And.Be(e3);

        // MRN casing/whitespace normalization
        TenantScopedCacheKeys.TryPatientLoginAttempts(TenantA, "  mrn-001 ", out var m1).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientLoginAttempts(TenantA, "MRN-001", out var m2).Should().BeTrue();
        m1.Should().Be(m2);

        // Date formatting is invariant across cultures (e.g., Arabic Hijri calendar)
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
            var morning = new DateTime(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);
            var evening = new DateTime(2026, 12, 14, 18, 30, 0, DateTimeKind.Utc);

            TenantScopedCacheKeys.TryDoctorAvailability(TenantA, SharedDoctorId, morning, gen, gen, out var d1).Should().BeTrue();
            TenantScopedCacheKeys.TryDoctorAvailability(TenantA, SharedDoctorId, evening, gen, gen, out var d2).Should().BeTrue();
            d1.Should().Be(d2);
            d1.Should().Contain(":d:2026-12-14:");
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void CacheKeys_WithMissingTenantIdOrInvalidGeneration_NeverProduceSharedKeys()
    {
        var date = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);
        const string gen = "gen1";

        TenantScopedCacheKeys.TryTodaysAppointments(Guid.Empty, date, null, gen, out var k1).Should().BeFalse();
        TenantScopedCacheKeys.TryTodaysAppointments(TenantA, date, null, "", out var k1g).Should().BeFalse();
        TenantScopedCacheKeys.TryTodaysAppointments(TenantA, date, null, "bad:gen*", out var k1b).Should().BeFalse();
        TenantScopedCacheKeys.TryTodaysAppointmentsPrefix(Guid.Empty, out var p1).Should().BeFalse();
        TenantScopedCacheKeys.TryTodaysAppointmentsGenerationKey(Guid.Empty, out var g1).Should().BeFalse();
        TenantScopedCacheKeys.TryDoctorsBySpecialty(Guid.Empty, MedicalSpecialty.Cardiology, 1, 10, gen, out var k2).Should().BeFalse();
        TenantScopedCacheKeys.TryDoctorsBySpecialty(TenantA, MedicalSpecialty.Cardiology, 1, 10, "", out var k2g).Should().BeFalse();
        TenantScopedCacheKeys.TryDoctorsBySpecialtyPrefix(Guid.Empty, out var p2).Should().BeFalse();
        TenantScopedCacheKeys.TryDoctorsBySpecialtyGenerationKey(Guid.Empty, out var g2).Should().BeFalse();
        TenantScopedCacheKeys.TryPatientSearch(Guid.Empty, "ahmed", 1, 20, gen, out var k3).Should().BeFalse();
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "ahmed", 1, 20, " ", out var k3g).Should().BeFalse();
        TenantScopedCacheKeys.TryPatientSearchPrefix(Guid.Empty, out var p3).Should().BeFalse();
        TenantScopedCacheKeys.TryPatientSearchGenerationKey(Guid.Empty, out var g3).Should().BeFalse();
        TenantScopedCacheKeys.TryDoctorAvailability(Guid.Empty, SharedDoctorId, date, gen, gen, out var k4).Should().BeFalse();
        TenantScopedCacheKeys.TryDoctorAvailability(TenantA, Guid.Empty, date, gen, gen, out var k4b).Should().BeFalse();
        TenantScopedCacheKeys.TryDoctorAvailability(TenantA, SharedDoctorId, date, "", gen, out var k4g1).Should().BeFalse();
        TenantScopedCacheKeys.TryDoctorAvailability(TenantA, SharedDoctorId, date, gen, "", out var k4g2).Should().BeFalse();
        TenantScopedCacheKeys.TryDoctorAvailabilityPrefix(Guid.Empty, SharedDoctorId, out var p4).Should().BeFalse();
        TenantScopedCacheKeys.TryDoctorAvailabilityDoctorGenerationKey(Guid.Empty, SharedDoctorId, out var g4a).Should().BeFalse();
        TenantScopedCacheKeys.TryDoctorAvailabilityDateGenerationKey(TenantA, Guid.Empty, date, out var g4b).Should().BeFalse();
        TenantScopedCacheKeys.TryPatientLoginAttempts(Guid.Empty, "MRN-001", out var k5).Should().BeFalse();
        TenantScopedCacheKeys.TryPatientLoginAttempts(TenantA, "   ", out var k5b).Should().BeFalse();

        new[] { k1, k1g, k1b, p1, g1, k2, k2g, p2, g2, k3, k3g, p3, g3, k4, k4b, k4g1, k4g2, p4, g4a, g4b, k5, k5b }
            .Should().AllBeEquivalentTo(string.Empty);
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 2. Cross-Tenant Cache Isolation Across All Five Consumers
    // ══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task GetTodaysAppointments_TenantACacheEntry_IsNeverReturnedToTenantB()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(TenantA);

        var apptA = CreateAppointment(TenantA, SharedDoctorId, DateTime.UtcNow.Date.AddHours(10), "Tenant A Complaint");
        var apptB = CreateAppointment(TenantB, SharedDoctorId, DateTime.UtcNow.Date.AddHours(11), "Tenant B Complaint");

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Appointments.GetByDateRangeAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => currentUser.TenantId == TenantA ? [apptA] : [apptB]);
        uow.Setup(u => u.ClinicalVisits.GetVisitIdsByAppointmentIdsAsync(
                It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, Guid>());

        var handler = new GetTodaysAppointmentsQueryHandler(uow.Object, cache, currentUser);

        var resA1 = await handler.Handle(new GetTodaysAppointmentsQuery(null), CancellationToken.None);
        var resA2 = await handler.Handle(new GetTodaysAppointmentsQuery(null), CancellationToken.None);

        currentUser.TenantId = TenantB;
        var resB1 = await handler.Handle(new GetTodaysAppointmentsQuery(null), CancellationToken.None);

        resA1.Value!.Should().ContainSingle(x => x.Id == apptA.Id);
        resA2.Value!.Should().ContainSingle(x => x.Id == apptA.Id);
        resB1.Value!.Should().ContainSingle(x => x.Id == apptB.Id);
        resB1.Value!.Should().NotContain(x => x.Id == apptA.Id);

        // Tenant A hit cache on 2nd call; Tenant B had to query its own DB data (2 total repo calls)
        uow.Verify(u => u.Appointments.GetByDateRangeAsync(
            It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task GetDoctorsBySpecialty_IsolatesTenantsAndDistinctPagination()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(TenantA);

        var docA1 = CreateDoctor(TenantA, "Alice", "Cardio", MedicalSpecialty.Cardiology, "LIC-A1");
        var docA2 = CreateDoctor(TenantA, "Aaron", "Heart", MedicalSpecialty.Cardiology, "LIC-A2");
        var docB1 = CreateDoctor(TenantB, "Bilal", "Cardio", MedicalSpecialty.Cardiology, "LIC-B1");

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Doctors.GetBySpecialtyAsync(MedicalSpecialty.Cardiology))
            .ReturnsAsync(() => currentUser.TenantId == TenantA ? [docA1, docA2] : [docB1]);

        var mapper = CreateDoctorMapperMock();
        var handler = new GetDoctorsBySpecialtyQueryHandler(uow.Object, mapper.Object, cache, currentUser);

        var aPage1 = await handler.Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.Cardiology, 1, 1), CancellationToken.None);
        var aPage2 = await handler.Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.Cardiology, 2, 1), CancellationToken.None);
        var aPage1Cached = await handler.Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.Cardiology, 1, 1), CancellationToken.None);

        currentUser.TenantId = TenantB;
        var bPage1 = await handler.Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.Cardiology, 1, 1), CancellationToken.None);

        aPage1.Value!.Items.Should().ContainSingle(d => d.Id == docA1.Id);
        aPage2.Value!.Items.Should().ContainSingle(d => d.Id == docA2.Id);
        aPage1Cached.Value!.Items.Should().ContainSingle(d => d.Id == docA1.Id);
        bPage1.Value!.Items.Should().ContainSingle(d => d.Id == docB1.Id);
        bPage1.Value!.Items.Should().NotContain(d => d.Id == docA1.Id);

        // 3 DB hits: A page 1, A page 2, B page 1 (A page 1 repeat was served from cache)
        uow.Verify(u => u.Doctors.GetBySpecialtyAsync(MedicalSpecialty.Cardiology), Times.Exactly(3));
    }

    [Fact]
    public async Task SearchPatients_IsolatesTenantsAndNormalizesSearchTerm()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(TenantA);

        var patientA = CreatePatient(TenantA, "Ahmed", "ClinicA", "29001011234561");
        var patientB = CreatePatient(TenantB, "Ahmed", "ClinicB", "29001011234562");

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Patients.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync((string term, int page, int size) =>
                currentUser.TenantId == TenantA
                    ? new DomainPagedResult([patientA], 1, page, size)
                    : new DomainPagedResult([patientB], 1, page, size));

        var mapper = CreatePatientMapperMock();
        var handler = new SearchPatientsQueryHandler(uow.Object, mapper.Object, cache, currentUser);

        var aFirst = await handler.Handle(new SearchPatientsQuery("Ahmed", 1, 20), CancellationToken.None);
        var aNormalized = await handler.Handle(new SearchPatientsQuery("  AHMED  ", 1, 20), CancellationToken.None);

        currentUser.TenantId = TenantB;
        var bFirst = await handler.Handle(new SearchPatientsQuery("Ahmed", 1, 20), CancellationToken.None);

        aFirst.Value!.Items.Should().ContainSingle(p => p.Id == patientA.Id);
        aNormalized.Value!.Items.Should().ContainSingle(p => p.Id == patientA.Id);
        bFirst.Value!.Items.Should().ContainSingle(p => p.Id == patientB.Id);
        bFirst.Value!.Items.Should().NotContain(p => p.Id == patientA.Id);

        // 2 DB hits: Tenant A ("Ahmed" hit cache on "  AHMED  "), Tenant B ("Ahmed")
        uow.Verify(u => u.Patients.SearchAsync(It.IsAny<string>(), 1, 20), Times.Exactly(2));
    }

    [Fact]
    public async Task GetDoctorAvailability_TenantACacheEntry_IsNeverReturnedToTenantB()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(TenantA);

        var targetDate = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc); // Monday
        var docA = CreateDoctorWithShift(TenantA, SharedDoctorId, targetDate.DayOfWeek, new TimeOnly(9, 0), new TimeOnly(10, 0), 30);
        var docB = CreateDoctorWithShift(TenantB, SharedDoctorId, targetDate.DayOfWeek, new TimeOnly(14, 0), new TimeOnly(15, 0), 30);

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Doctors.GetByIdAsync(SharedDoctorId))
            .ReturnsAsync(() => currentUser.TenantId == TenantA ? docA : docB);
        uow.Setup(u => u.Appointments.GetDoctorScheduleAsync(SharedDoctorId, targetDate))
            .ReturnsAsync([]);

        var mapper = CreateDoctorMapperMock();
        var handler = new GetDoctorAvailabilityQueryHandler(uow.Object, mapper.Object, cache, currentUser);

        var availA = await handler.Handle(new GetDoctorAvailabilityQuery(SharedDoctorId, targetDate), CancellationToken.None);
        currentUser.TenantId = TenantB;
        var availB = await handler.Handle(new GetDoctorAvailabilityQuery(SharedDoctorId, targetDate), CancellationToken.None);

        availA.IsSuccess.Should().BeTrue();
        availB.IsSuccess.Should().BeTrue();
        availA.Value!.Slots.Select(s => s.Time).Should().ContainInOrder(new TimeOnly(9, 0), new TimeOnly(9, 30));
        availB.Value!.Slots.Select(s => s.Time).Should().ContainInOrder(new TimeOnly(14, 0), new TimeOnly(14, 30));
    }

    [Fact]
    public async Task PatientLogin_FiveFailedAttemptsInTenantA_DoesNotLockOutSameMrnInTenantB()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(TenantA);

        var dobB = new DateOnly(1992, 5, 10);
        var patientB = CreatePatient(TenantB, "Sara", "ClinicB", "29205101234567", dobB);
        var userB = AppUser.Create("sarab", "sara@clinicb.test", "Sara", "ClinicB", "01012345678", "", UserRole.Patient, null, patientB.Id);
        userB.TenantId = TenantB;

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Patients.GetByMRNAsync("MRN-SHARED"))
            .ReturnsAsync(() => currentUser.TenantId == TenantA ? null : patientB);
        uow.Setup(u => u.Users.GetByPatientIdAsync(patientB.Id)).ReturnsAsync(userB);
        uow.Setup(u => u.Users.UpdateAsync(userB)).Returns(Task.CompletedTask);
        uow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var tokenService = new Mock<ITokenService>();
        tokenService.Setup(t => t.GenerateJwtToken(userB)).Returns("jwt-b");
        tokenService.Setup(t => t.GenerateRefreshToken()).Returns("refresh-b");

        var handler = new PatientLoginCommandHandler(uow.Object, tokenService.Object, cache, currentUser);

        // 5 failed attempts in Tenant A trigger lockout for Tenant A
        for (int i = 0; i < 5; i++)
        {
            var fail = await handler.Handle(new PatientLoginCommand { MRN = "MRN-SHARED", DateOfBirth = dobB }, CancellationToken.None);
            fail.IsSuccess.Should().BeFalse();
        }

        var lockedA = await handler.Handle(new PatientLoginCommand { MRN = "mrn-shared", DateOfBirth = dobB }, CancellationToken.None);
        lockedA.IsSuccess.Should().BeFalse();
        lockedA.Error.Should().Contain("temporarily locked");

        // Same MRN in Tenant B MUST NOT be locked out
        currentUser.TenantId = TenantB;
        var loginB = await handler.Handle(new PatientLoginCommand { MRN = "MRN-SHARED", DateOfBirth = dobB }, CancellationToken.None);
        loginB.IsSuccess.Should().BeTrue();
        loginB.Value!.Token.Should().Be("jwt-b");
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 3. Tenant-Scoped Invalidation & Non-Interference Across Tenants
    // ══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task AppointmentMutations_InvalidateOnlyTenantA_AndPreserveTenantB()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(TenantA);

        var oldDate = DateTime.UtcNow.Date.AddDays(2).AddHours(10);
        var newDate = DateTime.UtcNow.Date.AddDays(3).AddHours(11);
        var todayUtc = DateTime.UtcNow.Date;

        // Warm caches under active generations for Tenant A and Tenant B
        await cache.SetAsync(await GetActiveTodaysKeyAsync(cache, TenantA, todayUtc, null), new List<AppointmentListItemDto>(), TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveTodaysKeyAsync(cache, TenantA, todayUtc, SharedDoctorId), new List<AppointmentListItemDto>(), TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveTodaysKeyAsync(cache, TenantB, todayUtc, null), new List<AppointmentListItemDto>(), TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, oldDate), new DoctorAvailabilityDto { DoctorId = SharedDoctorId, Date = oldDate.Date }, TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, newDate), new DoctorAvailabilityDto { DoctorId = SharedDoctorId, Date = newDate.Date }, TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, oldDate), new DoctorAvailabilityDto { DoctorId = SharedDoctorId, Date = oldDate.Date }, TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, newDate), new DoctorAvailabilityDto { DoctorId = SharedDoctorId, Date = newDate.Date }, TimeSpan.FromMinutes(5));

        var appointmentA = CreateAppointment(TenantA, SharedDoctorId, oldDate, "Checkup");
        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Appointments.GetByIdAsync(appointmentA.Id)).ReturnsAsync(appointmentA);
        uow.Setup(u => u.Appointments.HasConflictAsync(SharedDoctorId, newDate, appointmentA.DurationMinutes)).ReturnsAsync(false);
        uow.Setup(u => u.Appointments.UpdateAsync(appointmentA)).Returns(Task.CompletedTask);
        uow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var rescheduleHandler = new RescheduleAppointmentCommandHandler(uow.Object, cache, currentUser);
        var rescheduleResult = await rescheduleHandler.Handle(
            new RescheduleAppointmentCommand { AppointmentId = appointmentA.Id, NewScheduledAt = newDate },
            CancellationToken.None);

        rescheduleResult.IsSuccess.Should().BeTrue();

        // Tenant A active-generation lookups (today + BOTH old and new availability dates) MUST miss
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantA, todayUtc, null))).Should().BeNull();
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantA, todayUtc, SharedDoctorId))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, oldDate))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, newDate))).Should().BeNull();

        // Tenant B active-generation entries MUST remain cached
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantB, todayUtc, null))).Should().NotBeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, oldDate))).Should().NotBeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, newDate))).Should().NotBeNull();
    }

    [Fact]
    public async Task AppointmentRescheduledEventHandler_InvalidatesTenantACaches_EvenWhenPatientHasNoPhone_AndPreservesTenantB()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(Guid.Empty); // Simulates background/async dispatch without HTTP claims

        var oldDate = DateTime.UtcNow.Date.AddDays(4).AddHours(9);
        var newDate = DateTime.UtcNow.Date.AddDays(5).AddHours(10);
        var appointmentA = CreateAppointment(TenantA, SharedDoctorId, newDate, "Follow-up");

        await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, oldDate), new DoctorAvailabilityDto { DoctorId = SharedDoctorId }, TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, newDate), new DoctorAvailabilityDto { DoctorId = SharedDoctorId }, TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, oldDate), new DoctorAvailabilityDto { DoctorId = SharedDoctorId }, TimeSpan.FromMinutes(5));

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Appointments.GetByIdAsync(appointmentA.Id)).ReturnsAsync(appointmentA);
        uow.Setup(u => u.Patients.GetByIdAsync(appointmentA.PatientId)).ReturnsAsync((Patient?)null); // Missing patient/phone
        uow.Setup(u => u.Doctors.GetByIdAsync(SharedDoctorId)).ReturnsAsync((Doctor?)null);

        var eventHandler = new AppointmentRescheduledEventHandler(
            Mock.Of<ISmsService>(),
            Mock.Of<ISchedulerService>(),
            cache,
            uow.Object,
            currentUser,
            NullLogger<AppointmentRescheduledEventHandler>.Instance);

        await eventHandler.Handle(
            new DomainEventNotification<AppointmentRescheduledEvent>(
                new AppointmentRescheduledEvent(appointmentA.Id, oldDate, newDate, DateTime.UtcNow)),
            CancellationToken.None);

        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, oldDate))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, newDate))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, oldDate))).Should().NotBeNull();
    }

    [Fact]
    public async Task PatientWriteCommands_InvalidateTenantASearchCaches_WithoutEvictingTenantB()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(TenantA);

        var patientA1 = CreatePatient(TenantA, "Omar", "First", "29001011234561");
        var patientA2 = CreatePatient(TenantA, "Omar", "Second", "29001011234563");
        var patientB1 = CreatePatient(TenantB, "Omar", "OtherTenant", "29001011234562");

        var tenantAPatients = new List<Patient> { patientA1 };
        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Patients.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync((string _, int page, int size) =>
                currentUser.TenantId == TenantA
                    ? new DomainPagedResult(tenantAPatients.ToList(), tenantAPatients.Count, page, size)
                    : new DomainPagedResult([patientB1], 1, page, size));
        uow.Setup(u => u.Patients.GetByNationalIdAsync(It.IsAny<string>())).ReturnsAsync((Patient?)null);
        uow.Setup(u => u.Patients.AddAsync(It.IsAny<Patient>()))
            .Callback<Patient>(p =>
            {
                p.TenantId = TenantA;
                tenantAPatients.Add(patientA2);
            })
            .Returns(Task.CompletedTask);
        uow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var mapper = CreatePatientMapperMock();
        var searchHandler = new SearchPatientsQueryHandler(uow.Object, mapper.Object, cache, currentUser);
        var registerHandler = new RegisterPatientCommandHandler(uow.Object, mapper.Object, cache, currentUser);

        // Warm caches for Tenant A and Tenant B
        var beforeA = await searchHandler.Handle(new SearchPatientsQuery("Omar", 1, 20), CancellationToken.None);
        beforeA.Value!.TotalCount.Should().Be(1);

        currentUser.TenantId = TenantB;
        var beforeB = await searchHandler.Handle(new SearchPatientsQuery("Omar", 1, 20), CancellationToken.None);
        beforeB.Value!.TotalCount.Should().Be(1);

        // Register a new patient in Tenant A -> must invalidate Tenant A cache only
        currentUser.TenantId = TenantA;
        var registerResult = await registerHandler.Handle(new RegisterPatientCommand
        {
            FirstName = "Omar",
            LastName = "Second",
            DateOfBirth = new DateOnly(1995, 1, 1),
            Gender = Gender.Male,
            BloodType = BloodType.OPos,
            NationalId = "29501011234563",
            Phone = "01012345678",
            Street = "1 Main St",
            City = "Cairo",
            Governorate = "Cairo",
            MaritalStatus = MaritalStatus.Single
        }, CancellationToken.None);
        registerResult.IsSuccess.Should().BeTrue();

        // Tenant A MUST now observe fresh data (2 patients, not stale 1)
        var afterA = await searchHandler.Handle(new SearchPatientsQuery("Omar", 1, 20), CancellationToken.None);
        afterA.Value!.TotalCount.Should().Be(2);

        // Tenant B MUST still be served from cache (no additional DB call for Tenant B)
        currentUser.TenantId = TenantB;
        var afterB = await searchHandler.Handle(new SearchPatientsQuery("Omar", 1, 20), CancellationToken.None);
        afterB.Value!.TotalCount.Should().Be(1);

        // Total SearchAsync calls: 1 (A before) + 1 (B before) + 1 (A after invalidation) = 3 (NOT 4!)
        uow.Verify(u => u.Patients.SearchAsync(It.IsAny<string>(), 1, 20), Times.Exactly(3));
    }

    [Fact]
    public async Task DoctorShiftMutation_InvalidatesOnlyTargetDoctorAndTenant_PreservesOtherDoctorAndTenantB()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(TenantA);

        var targetDate = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);
        var doctorA1 = CreateDoctor(TenantA, "Doc", "One", MedicalSpecialty.Cardiology, "LIC-1");
        SetEntityId(doctorA1, SharedDoctorId);

        await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, targetDate), new DoctorAvailabilityDto { DoctorId = SharedDoctorId }, TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantA, OtherDoctorId, targetDate), new DoctorAvailabilityDto { DoctorId = OtherDoctorId }, TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, targetDate), new DoctorAvailabilityDto { DoctorId = SharedDoctorId }, TimeSpan.FromMinutes(5));

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Doctors.GetByIdAsync(SharedDoctorId)).ReturnsAsync(doctorA1);
        uow.Setup(u => u.Doctors.UpdateAsync(doctorA1)).Returns(Task.CompletedTask);
        uow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var addShiftHandler = new AddWorkingShiftCommandHandler(uow.Object, cache, currentUser);
        var result = await addShiftHandler.Handle(new AddWorkingShiftCommand
        {
            DoctorId = SharedDoctorId,
            DayOfWeek = DayOfWeek.Monday,
            StartTime = new TimeOnly(9, 0),
            EndTime = new TimeOnly(12, 0),
            SlotDurationMinutes = 30
        }, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, targetDate))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, OtherDoctorId, targetDate))).Should().NotBeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, targetDate))).Should().NotBeNull();
    }

    [Fact]
    public async Task ProcessMissedAppointments_BackgroundJob_InvalidatesOnlyAffectedTenants()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(Guid.Empty); // No HTTP user in Hangfire job

        var missedDate = DateTime.UtcNow.Date.AddHours(8);
        var missedApptA = CreateAppointment(TenantA, SharedDoctorId, missedDate, "Missed Visit");

        await cache.SetAsync(await GetActiveTodaysKeyAsync(cache, TenantA, DateTime.UtcNow.Date, null), new List<AppointmentListItemDto>(), TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveTodaysKeyAsync(cache, TenantB, DateTime.UtcNow.Date, null), new List<AppointmentListItemDto>(), TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, missedDate), new DoctorAvailabilityDto { DoctorId = SharedDoctorId }, TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, missedDate), new DoctorAvailabilityDto { DoctorId = SharedDoctorId }, TimeSpan.FromMinutes(5));

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Appointments.GetMissedAppointmentsAsync(It.IsAny<DateTime>())).ReturnsAsync([missedApptA]);
        uow.Setup(u => u.Appointments.UpdateAsync(missedApptA)).Returns(Task.CompletedTask);
        uow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var handler = new ProcessMissedAppointmentsCommandHandler(uow.Object, cache, currentUser);
        var res = await handler.Handle(new ProcessMissedAppointmentsCommand(), CancellationToken.None);

        res.IsSuccess.Should().BeTrue();
        res.Value.Should().Be(1);
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantA, DateTime.UtcNow.Date, null))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, missedDate))).Should().BeNull();
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantB, DateTime.UtcNow.Date, null))).Should().NotBeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, missedDate))).Should().NotBeNull();
    }

    [Fact]
    public async Task BookCancelStatusAndVisitCommands_InvalidateTenantAOnly_AndPreserveTenantB()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(TenantA);

        var scheduledAt = DateTime.UtcNow.Date.AddDays(1).AddHours(10);
        var todayUtc = DateTime.UtcNow.Date;

        async Task SeedAsync()
        {
            await cache.SetAsync(await GetActiveTodaysKeyAsync(cache, TenantA, todayUtc, null), new List<AppointmentListItemDto>(), TimeSpan.FromMinutes(5));
            await cache.SetAsync(await GetActiveTodaysKeyAsync(cache, TenantB, todayUtc, null), new List<AppointmentListItemDto>(), TimeSpan.FromMinutes(5));
            await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, scheduledAt), new DoctorAvailabilityDto { DoctorId = SharedDoctorId }, TimeSpan.FromMinutes(5));
            await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, scheduledAt), new DoctorAvailabilityDto { DoctorId = SharedDoctorId }, TimeSpan.FromMinutes(5));
        }

        var patientA = CreatePatient(TenantA, "Nadia", "Ali", "29001011234561");
        var doctorA = CreateDoctorWithShift(TenantA, SharedDoctorId, scheduledAt.DayOfWeek, new TimeOnly(8, 0), new TimeOnly(18, 0), 30);
        var mapper = new Mock<IMapper>();
        mapper.Setup(m => m.Map<AppointmentDto>(It.IsAny<Appointment>())).Returns(new AppointmentDto { Id = Guid.NewGuid() });
        mapper.Setup(m => m.Map<ClinicalVisitDto>(It.IsAny<ClinicalVisit>())).Returns(new ClinicalVisitDto { Id = Guid.NewGuid() });

        // 1. BookAppointmentCommand
        await SeedAsync();
        var bookUow = new Mock<IUnitOfWork>();
        bookUow.Setup(u => u.Patients.GetByIdAsync(patientA.Id)).ReturnsAsync(patientA);
        bookUow.Setup(u => u.Doctors.GetByIdAsync(SharedDoctorId)).ReturnsAsync(doctorA);
        bookUow.Setup(u => u.Appointments.HasConflictAsync(SharedDoctorId, scheduledAt, 30)).ReturnsAsync(false);
        bookUow.Setup(u => u.Appointments.AddAsync(It.IsAny<Appointment>())).Returns(Task.CompletedTask);
        bookUow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);
        var bookRes = await new BookAppointmentCommandHandler(bookUow.Object, mapper.Object, cache, currentUser)
            .Handle(new BookAppointmentCommand
            {
                PatientId = patientA.Id,
                DoctorId = SharedDoctorId,
                ClinicId = TenantA,
                ScheduledAt = scheduledAt,
                DurationMinutes = 30,
                Priority = AppointmentPriority.Routine,
                VisitType = VisitType.InPerson,
                ChiefComplaint = "Routine examination"
            }, CancellationToken.None);
        bookRes.IsSuccess.Should().BeTrue();
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantA, todayUtc, null))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, scheduledAt))).Should().BeNull();
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantB, todayUtc, null))).Should().NotBeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, scheduledAt))).Should().NotBeNull();

        // 2. Confirm -> CheckIn -> Start -> CreateClinicalVisit -> Complete -> Cancel/NoShow
        var appt = CreateAppointment(TenantA, SharedDoctorId, scheduledAt, "Follow-up");
        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Appointments.GetByIdAsync(appt.Id)).ReturnsAsync(appt);
        uow.Setup(u => u.Appointments.UpdateAsync(appt)).Returns(Task.CompletedTask);
        uow.Setup(u => u.ClinicalVisits.GetByAppointmentIdAsync(appt.Id)).ReturnsAsync((ClinicalVisit?)null);
        uow.Setup(u => u.ClinicalVisits.AddAsync(It.IsAny<ClinicalVisit>())).Returns(Task.CompletedTask);
        uow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        await SeedAsync();
        (await new ConfirmAppointmentCommandHandler(uow.Object, mapper.Object, cache, currentUser)
            .Handle(new ConfirmAppointmentCommand(appt.Id), CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantA, todayUtc, null))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, scheduledAt))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, scheduledAt))).Should().NotBeNull();

        await SeedAsync();
        (await new CheckInAppointmentCommandHandler(uow.Object, mapper.Object, cache, currentUser)
            .Handle(new CheckInAppointmentCommand(appt.Id), CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantA, todayUtc, null))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, scheduledAt))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, scheduledAt))).Should().NotBeNull();

        await SeedAsync();
        var senderMock = new Mock<ISender>();
        senderMock.Setup(s => s.Send(It.IsAny<CreateClinicalVisitCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<ClinicalVisitDto>.Success(new ClinicalVisitDto { Id = Guid.NewGuid() }));
        (await new StartAppointmentCommandHandler(uow.Object, mapper.Object, senderMock.Object, cache, currentUser)
            .Handle(new StartAppointmentCommand(appt.Id), CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantA, todayUtc, null))).Should().BeNull();
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantB, todayUtc, null))).Should().NotBeNull();

        await SeedAsync();
        (await new CreateClinicalVisitCommandHandler(uow.Object, mapper.Object, cache, currentUser)
            .Handle(new CreateClinicalVisitCommand { AppointmentId = appt.Id }, CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantA, todayUtc, null))).Should().BeNull();
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantB, todayUtc, null))).Should().NotBeNull();

        await SeedAsync();
        (await new CompleteAppointmentCommandHandler(uow.Object, mapper.Object, cache, currentUser)
            .Handle(new CompleteAppointmentCommand(appt.Id), CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantA, todayUtc, null))).Should().BeNull();
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantB, todayUtc, null))).Should().NotBeNull();

        // CancelAppointmentCommand & MarkNoShowCommand & AppointmentCancelledEventHandler
        var cancelAppt = CreateAppointment(TenantA, SharedDoctorId, scheduledAt, "Cancel me");
        uow.Setup(u => u.Appointments.GetByIdAsync(cancelAppt.Id)).ReturnsAsync(cancelAppt);
        uow.Setup(u => u.Appointments.UpdateAsync(cancelAppt)).Returns(Task.CompletedTask);
        await SeedAsync();
        (await new CancelAppointmentCommandHandler(uow.Object, cache, currentUser)
            .Handle(new CancelAppointmentCommand { AppointmentId = cancelAppt.Id, Reason = "Patient unable to attend" }, CancellationToken.None))
            .IsSuccess.Should().BeTrue();
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantA, todayUtc, null))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, scheduledAt))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, scheduledAt))).Should().NotBeNull();

        await SeedAsync();
        uow.Setup(u => u.Patients.GetByIdAsync(cancelAppt.PatientId)).ReturnsAsync((Patient?)null);
        await new AppointmentCancelledEventHandler(
                Mock.Of<ISmsService>(), Mock.Of<ISchedulerService>(), cache, uow.Object, currentUser,
                NullLogger<AppointmentCancelledEventHandler>.Instance)
            .Handle(new DomainEventNotification<AppointmentCancelledEvent>(
                new AppointmentCancelledEvent(cancelAppt.Id, "Patient unable to attend", DateTime.UtcNow)), CancellationToken.None);
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantA, todayUtc, null))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, scheduledAt))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, scheduledAt))).Should().NotBeNull();

        var noShowAppt = CreateAppointment(TenantA, SharedDoctorId, scheduledAt, "No show");
        uow.Setup(u => u.Appointments.GetByIdAsync(noShowAppt.Id)).ReturnsAsync(noShowAppt);
        uow.Setup(u => u.Appointments.UpdateAsync(noShowAppt)).Returns(Task.CompletedTask);
        await SeedAsync();
        (await new MarkNoShowCommandHandler(uow.Object, mapper.Object, cache, currentUser)
            .Handle(new MarkNoShowCommand(noShowAppt.Id), CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantA, todayUtc, null))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, scheduledAt))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, scheduledAt))).Should().NotBeNull();
    }

    [Fact]
    public async Task DoctorCommands_CreateUpdateUnavailableRemoveShift_InvalidateTenantAOnly()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(TenantA);
        var targetDate = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);

        async Task SeedAsync()
        {
            await cache.SetAsync(await GetActiveDoctorsKeyAsync(cache, TenantA, MedicalSpecialty.Cardiology, 1, 10), PagedResult<DoctorSummaryDto>.Create([], 0, 1, 10), TimeSpan.FromMinutes(5));
            await cache.SetAsync(await GetActiveDoctorsKeyAsync(cache, TenantB, MedicalSpecialty.Cardiology, 1, 10), PagedResult<DoctorSummaryDto>.Create([], 0, 1, 10), TimeSpan.FromMinutes(5));
            await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, targetDate), new DoctorAvailabilityDto { DoctorId = SharedDoctorId }, TimeSpan.FromMinutes(5));
            await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, targetDate), new DoctorAvailabilityDto { DoctorId = SharedDoctorId }, TimeSpan.FromMinutes(5));
        }

        var docA = CreateDoctorWithShift(TenantA, SharedDoctorId, DayOfWeek.Monday, new TimeOnly(9, 0), new TimeOnly(12, 0), 30);
        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Doctors.AddAsync(It.IsAny<Doctor>())).Returns(Task.CompletedTask);
        uow.Setup(u => u.Doctors.GetByIdAsync(SharedDoctorId)).ReturnsAsync(docA);
        uow.Setup(u => u.Doctors.UpdateAsync(docA)).Returns(Task.CompletedTask);
        uow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var mapper = CreateDoctorMapperMock();
        mapper.Setup(m => m.Map<DoctorDto>(It.IsAny<Doctor>())).Returns(new DoctorDto { Id = SharedDoctorId });

        // CreateDoctorCommand
        await SeedAsync();
        (await new CreateDoctorCommandHandler(uow.Object, mapper.Object, cache, currentUser)
            .Handle(new CreateDoctorCommand
            {
                FirstName = "Hany",
                LastName = "Heart",
                Specialty = MedicalSpecialty.Cardiology,
                LicenseNumber = "LIC-900",
                Phone = "01012345678",
                ConsultationFee = 300,
                FollowUpFee = 150
            }, CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await cache.GetAsync<PagedResult<DoctorSummaryDto>>(await GetActiveDoctorsKeyAsync(cache, TenantA, MedicalSpecialty.Cardiology, 1, 10))).Should().BeNull();
        (await cache.GetAsync<PagedResult<DoctorSummaryDto>>(await GetActiveDoctorsKeyAsync(cache, TenantB, MedicalSpecialty.Cardiology, 1, 10))).Should().NotBeNull();

        // UpdateDoctorCommand
        await SeedAsync();
        (await new UpdateDoctorCommandHandler(uow.Object, cache, currentUser)
            .Handle(new UpdateDoctorCommand { DoctorId = SharedDoctorId, ConsultationFee = 350, FollowUpFee = 180, IsAvailable = true }, CancellationToken.None))
            .IsSuccess.Should().BeTrue();
        (await cache.GetAsync<PagedResult<DoctorSummaryDto>>(await GetActiveDoctorsKeyAsync(cache, TenantA, MedicalSpecialty.Cardiology, 1, 10))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, targetDate))).Should().BeNull();
        (await cache.GetAsync<PagedResult<DoctorSummaryDto>>(await GetActiveDoctorsKeyAsync(cache, TenantB, MedicalSpecialty.Cardiology, 1, 10))).Should().NotBeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, targetDate))).Should().NotBeNull();

        // RemoveWorkingShiftCommand
        await SeedAsync();
        (await new RemoveWorkingShiftCommandHandler(uow.Object, cache, currentUser)
            .Handle(new RemoveWorkingShiftCommand(SharedDoctorId, DayOfWeek.Monday), CancellationToken.None))
            .IsSuccess.Should().BeTrue();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, targetDate))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, targetDate))).Should().NotBeNull();

        // SetDoctorUnavailableCommand
        await SeedAsync();
        (await new SetDoctorUnavailableCommandHandler(uow.Object, cache, currentUser)
            .Handle(new SetDoctorUnavailableCommand { DoctorId = SharedDoctorId, Reason = "Conference" }, CancellationToken.None))
            .IsSuccess.Should().BeTrue();
        (await cache.GetAsync<PagedResult<DoctorSummaryDto>>(await GetActiveDoctorsKeyAsync(cache, TenantA, MedicalSpecialty.Cardiology, 1, 10))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, targetDate))).Should().BeNull();
        (await cache.GetAsync<PagedResult<DoctorSummaryDto>>(await GetActiveDoctorsKeyAsync(cache, TenantB, MedicalSpecialty.Cardiology, 1, 10))).Should().NotBeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, targetDate))).Should().NotBeNull();
    }

    [Fact]
    public async Task PatientCommands_SelfRegisterUpdateDeactivate_InvalidateTenantAOnly()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(TenantA);

        async Task SeedAsync()
        {
            await cache.SetAsync(await GetActivePatientsKeyAsync(cache, TenantA, "layla", 1, 20), PagedResult<PatientSummaryDto>.Create([], 0, 1, 20), TimeSpan.FromMinutes(5));
            await cache.SetAsync(await GetActivePatientsKeyAsync(cache, TenantB, "layla", 1, 20), PagedResult<PatientSummaryDto>.Create([], 0, 1, 20), TimeSpan.FromMinutes(5));
        }

        var patientA = CreatePatient(TenantA, "Layla", "Hassan", "29101011234567");
        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Patients.GetByNationalIdAsync(It.IsAny<string>())).ReturnsAsync((Patient?)null);
        uow.Setup(u => u.Patients.AddAsync(It.IsAny<Patient>())).Returns(Task.CompletedTask);
        uow.Setup(u => u.Patients.GetByIdAsync(patientA.Id)).ReturnsAsync(patientA);
        uow.Setup(u => u.Patients.UpdateAsync(patientA)).Returns(Task.CompletedTask);
        uow.Setup(u => u.Patients.SoftDeleteAsync(patientA.Id)).Returns(Task.CompletedTask);
        uow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var mapper = CreatePatientMapperMock();

        // SelfRegisterPatientCommand
        await SeedAsync();
        (await new SelfRegisterPatientCommandHandler(uow.Object, mapper.Object, cache, currentUser)
            .Handle(new SelfRegisterPatientCommand
            {
                FirstName = "Layla",
                LastName = "Hassan",
                DateOfBirth = new DateOnly(1991, 1, 1),
                Gender = Gender.Female,
                BloodType = BloodType.APos,
                NationalId = "29101011234568",
                Phone = "01012345678"
            }, CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await cache.GetAsync<PagedResult<PatientSummaryDto>>(await GetActivePatientsKeyAsync(cache, TenantA, "layla", 1, 20))).Should().BeNull();
        (await cache.GetAsync<PagedResult<PatientSummaryDto>>(await GetActivePatientsKeyAsync(cache, TenantB, "layla", 1, 20))).Should().NotBeNull();

        // UpdatePatientCommand
        await SeedAsync();
        (await new UpdatePatientCommandHandler(uow.Object, mapper.Object, cache, currentUser)
            .Handle(new UpdatePatientCommand { PatientId = patientA.Id, Phone = "01112345678", Email = "layla@test.com" }, CancellationToken.None))
            .IsSuccess.Should().BeTrue();
        (await cache.GetAsync<PagedResult<PatientSummaryDto>>(await GetActivePatientsKeyAsync(cache, TenantA, "layla", 1, 20))).Should().BeNull();
        (await cache.GetAsync<PagedResult<PatientSummaryDto>>(await GetActivePatientsKeyAsync(cache, TenantB, "layla", 1, 20))).Should().NotBeNull();

        // DeactivatePatientCommand
        await SeedAsync();
        (await new DeactivatePatientCommandHandler(uow.Object, cache, currentUser)
            .Handle(new DeactivatePatientCommand(patientA.Id, "Patient moved"), CancellationToken.None))
            .IsSuccess.Should().BeTrue();
        (await cache.GetAsync<PagedResult<PatientSummaryDto>>(await GetActivePatientsKeyAsync(cache, TenantA, "layla", 1, 20))).Should().BeNull();
        (await cache.GetAsync<PagedResult<PatientSummaryDto>>(await GetActivePatientsKeyAsync(cache, TenantB, "layla", 1, 20))).Should().NotBeNull();
    }

    [Fact]
    public async Task RegisterCommandAndVisitFinalizedEvent_InvalidateTenantAOnly_AndPreserveTenantB()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(TenantA);
        var todayUtc = DateTime.UtcNow.Date;

        await cache.SetAsync(await GetActivePatientsKeyAsync(cache, TenantA, "newuser", 1, 20), PagedResult<PatientSummaryDto>.Create([], 0, 1, 20), TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActivePatientsKeyAsync(cache, TenantB, "newuser", 1, 20), PagedResult<PatientSummaryDto>.Create([], 0, 1, 20), TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveDoctorsKeyAsync(cache, TenantA, MedicalSpecialty.GeneralPractice, 1, 10), PagedResult<DoctorSummaryDto>.Create([], 0, 1, 10), TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveDoctorsKeyAsync(cache, TenantB, MedicalSpecialty.GeneralPractice, 1, 10), PagedResult<DoctorSummaryDto>.Create([], 0, 1, 10), TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveTodaysKeyAsync(cache, TenantA, todayUtc, null), new List<AppointmentListItemDto>(), TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveTodaysKeyAsync(cache, TenantB, todayUtc, null), new List<AppointmentListItemDto>(), TimeSpan.FromMinutes(5));

        AppUser? savedUser = null;
        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Users.GetByUsernameAsync(It.IsAny<string>())).ReturnsAsync((AppUser?)null);
        uow.Setup(u => u.Users.GetByEmailAsync(It.IsAny<string>())).ReturnsAsync(() => savedUser);
        uow.Setup(u => u.Users.AddAsync(It.IsAny<AppUser>())).Callback<AppUser>(u => savedUser = u).Returns(Task.CompletedTask);
        uow.Setup(u => u.Users.UpdateAsync(It.IsAny<AppUser>())).Returns(Task.CompletedTask);
        uow.Setup(u => u.Patients.AddAsync(It.IsAny<Patient>())).Callback<Patient>(p => p.TenantId = TenantA).Returns(Task.CompletedTask);
        uow.Setup(u => u.Doctors.AddAsync(It.IsAny<Doctor>())).Callback<Doctor>(d => d.TenantId = TenantA).Returns(Task.CompletedTask);
        uow.Setup(u => u.ExecuteStrategyAsync(It.IsAny<Func<Task>>())).Returns<Func<Task>>(fn => fn());
        uow.Setup(u => u.BeginTransactionAsync()).Returns(Task.CompletedTask);
        uow.Setup(u => u.CommitTransactionAsync()).Returns(Task.CompletedTask);
        uow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var hasher = new Mock<IPasswordHasher<AppUser>>();
        hasher.Setup(h => h.HashPassword(It.IsAny<AppUser>(), It.IsAny<string>())).Returns("hashed");

        var registerHandler = new RegisterCommandHandler(uow.Object, hasher.Object, cache, currentUser);

        // Register Patient -> invalidates Tenant A patient search only
        var regPatient = await registerHandler.Handle(new RegisterCommand
        {
            Username = "pat1", Email = "pat1@test.com", Password = "Password1!",
            FirstName = "New", LastName = "Patient", PhoneNumber = "01012345678", Role = "Patient"
        }, CancellationToken.None);
        regPatient.IsSuccess.Should().BeTrue();
        (await cache.GetAsync<PagedResult<PatientSummaryDto>>(await GetActivePatientsKeyAsync(cache, TenantA, "newuser", 1, 20))).Should().BeNull();
        (await cache.GetAsync<PagedResult<PatientSummaryDto>>(await GetActivePatientsKeyAsync(cache, TenantB, "newuser", 1, 20))).Should().NotBeNull();
        (await cache.GetAsync<PagedResult<DoctorSummaryDto>>(await GetActiveDoctorsKeyAsync(cache, TenantA, MedicalSpecialty.GeneralPractice, 1, 10))).Should().NotBeNull();

        // Register Doctor -> invalidates Tenant A doctors by specialty only
        savedUser = null;
        var regDoctor = await registerHandler.Handle(new RegisterCommand
        {
            Username = "doc1", Email = "doc1@test.com", Password = "Password1!",
            FirstName = "New", LastName = "Doctor", PhoneNumber = "01012345679", Role = "Doctor"
        }, CancellationToken.None);
        regDoctor.IsSuccess.Should().BeTrue();
        (await cache.GetAsync<PagedResult<DoctorSummaryDto>>(await GetActiveDoctorsKeyAsync(cache, TenantA, MedicalSpecialty.GeneralPractice, 1, 10))).Should().BeNull();
        (await cache.GetAsync<PagedResult<DoctorSummaryDto>>(await GetActiveDoctorsKeyAsync(cache, TenantB, MedicalSpecialty.GeneralPractice, 1, 10))).Should().NotBeNull();

        // VisitFinalizedEventHandler -> completes appointment & invalidates Tenant A today's appointments only
        var apptA = CreateAppointment(TenantA, SharedDoctorId, todayUtc.AddHours(10), "Visit");
        apptA.Confirm();
        apptA.CheckIn();
        apptA.Start();
        var visitA = ClinicalVisit.Create(apptA.Id, SharedDoctorId, apptA.PatientId, DateTime.UtcNow);
        visitA.TenantId = TenantA;

        uow.Setup(u => u.ClinicalVisits.GetByIdAsync(visitA.Id)).ReturnsAsync(visitA);
        uow.Setup(u => u.Appointments.GetByIdAsync(apptA.Id)).ReturnsAsync(apptA);
        uow.Setup(u => u.Appointments.UpdateAsync(apptA)).Returns(Task.CompletedTask);
        uow.Setup(u => u.Patients.GetByIdAsync(visitA.PatientId)).ReturnsAsync((Patient?)null);

        var visitHandler = new VisitFinalizedEventHandler(Mock.Of<IEmailService>(), uow.Object, cache, currentUser);
        await visitHandler.Handle(
            new DomainEventNotification<VisitFinalizedEvent>(new VisitFinalizedEvent(visitA.Id, apptA.PatientId, SharedDoctorId, DateTime.UtcNow)),
            CancellationToken.None);

        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantA, todayUtc, null))).Should().BeNull();
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantB, todayUtc, null))).Should().NotBeNull();
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 4. Missing TenantId Safety (Never Fall Back to Shared Cache)
    // ══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task AllReadConsumers_WithMissingTenantId_BypassCacheCompletely()
    {
        var cacheMock = new Mock<ICacheService>(MockBehavior.Strict);
        var currentUser = new MutableCurrentUserService(Guid.Empty);

        var targetDate = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);
        var doc = CreateDoctorWithShift(Guid.Empty, SharedDoctorId, targetDate.DayOfWeek, new TimeOnly(9, 0), new TimeOnly(10, 0), 30);

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Appointments.GetByDateRangeAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        uow.Setup(u => u.ClinicalVisits.GetVisitIdsByAppointmentIdsAsync(
                It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, Guid>());
        uow.Setup(u => u.Doctors.GetBySpecialtyAsync(MedicalSpecialty.Cardiology)).ReturnsAsync([]);
        uow.Setup(u => u.Patients.SearchAsync(It.IsAny<string>(), 1, 20))
            .ReturnsAsync(new DomainPagedResult([], 0, 1, 20));
        uow.Setup(u => u.Doctors.GetByIdAsync(SharedDoctorId)).ReturnsAsync(doc);
        uow.Setup(u => u.Appointments.GetDoctorScheduleAsync(SharedDoctorId, targetDate)).ReturnsAsync([]);

        var doctorMapper = CreateDoctorMapperMock();
        var patientMapper = CreatePatientMapperMock();

        // Strict cacheMock throws if ANY GetAsync/SetAsync/RemoveAsync/RemoveByPrefixAsync is invoked
        var r1 = await new GetTodaysAppointmentsQueryHandler(uow.Object, cacheMock.Object, currentUser)
            .Handle(new GetTodaysAppointmentsQuery(null), CancellationToken.None);
        var r2 = await new GetDoctorsBySpecialtyQueryHandler(uow.Object, doctorMapper.Object, cacheMock.Object, currentUser)
            .Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.Cardiology, 1, 10), CancellationToken.None);
        var r3 = await new SearchPatientsQueryHandler(uow.Object, patientMapper.Object, cacheMock.Object, currentUser)
            .Handle(new SearchPatientsQuery("Ahmed", 1, 20), CancellationToken.None);
        var r4 = await new GetDoctorAvailabilityQueryHandler(uow.Object, doctorMapper.Object, cacheMock.Object, currentUser)
            .Handle(new GetDoctorAvailabilityQuery(SharedDoctorId, targetDate), CancellationToken.None);

        r1.IsSuccess.Should().BeTrue();
        r2.IsSuccess.Should().BeTrue();
        r3.IsSuccess.Should().BeTrue();
        r4.IsSuccess.Should().BeTrue();

        // Invalidation helpers with Guid.Empty must also be strict no-ops
        await cacheMock.Object.InvalidateTodaysAppointmentsAsync(Guid.Empty);
        await cacheMock.Object.InvalidateDoctorsBySpecialtyAsync(Guid.Empty);
        await cacheMock.Object.InvalidatePatientSearchAsync(Guid.Empty);
        await cacheMock.Object.InvalidateDoctorAvailabilityAsync(Guid.Empty, SharedDoctorId, targetDate);
        await cacheMock.Object.InvalidateDoctorAvailabilityForDoctorAsync(Guid.Empty, SharedDoctorId);
    }

    [Fact]
    public async Task PatientLogin_WithMissingTenantId_FailsClosedWithoutTouchingCacheOrDatabase()
    {
        var cacheMock = new Mock<ICacheService>(MockBehavior.Strict);
        var uowMock = new Mock<IUnitOfWork>(MockBehavior.Strict);
        var tokenMock = new Mock<ITokenService>(MockBehavior.Strict);
        var currentUser = new MutableCurrentUserService(Guid.Empty);

        var handler = new PatientLoginCommandHandler(uowMock.Object, tokenMock.Object, cacheMock.Object, currentUser);
        var result = await handler.Handle(
            new PatientLoginCommand { MRN = "MRN-001", DateOfBirth = new DateOnly(1990, 1, 1) },
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Contain("Tenant context");
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 5. Shared Cache Services (MemoryCacheService & RedisCacheService)
    // ══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task MemoryCacheService_RemoveByPrefix_EvictsOnlyMatchingPrefixAndHandlesOverwrites()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);

        await cache.SetAsync("mq:t:a:patients:search:1", "v1", TimeSpan.FromMinutes(5));
        // Overwrite the same key to verify PostEvictionCallback(Replaced) does not untrack the live entry
        await cache.SetAsync("mq:t:a:patients:search:1", "v2", TimeSpan.FromMinutes(5));
        await cache.SetAsync("mq:t:a:patients:search:2", "v3", TimeSpan.FromMinutes(5));
        await cache.SetAsync("mq:t:b:patients:search:1", "other-tenant", TimeSpan.FromMinutes(5));

        // Empty/null prefix must never wipe the cache
        await cache.RemoveByPrefixAsync(string.Empty);
        await cache.RemoveByPrefixAsync(null!);
        (await cache.GetAsync<string>("mq:t:a:patients:search:1")).Should().Be("v2");

        // Wait briefly to allow any async PostEvictionCallback from overwrite to run
        await Task.Delay(50);

        await cache.RemoveByPrefixAsync("mq:t:a:patients:search:");

        (await cache.GetAsync<string>("mq:t:a:patients:search:1")).Should().BeNull();
        (await cache.GetAsync<string>("mq:t:a:patients:search:2")).Should().BeNull();
        (await cache.GetAsync<string>("mq:t:b:patients:search:1")).Should().Be("other-tenant");
    }

    [Fact]
    public async Task RedisCacheService_RemoveByPrefix_GuardsEmptyPrefixEscapesGlobsAndSkipsReplicas()
    {
        var dbMock = new Mock<IDatabase>();
        dbMock.SetupGet(d => d.Database).Returns(0);

        var primaryEndpoint = new DnsEndPoint("redis-primary", 6379);
        var replicaEndpoint = new DnsEndPoint("redis-replica", 6379);

        var primaryServer = new Mock<IServer>();
        primaryServer.SetupGet(s => s.IsConnected).Returns(true);
        primaryServer.SetupGet(s => s.IsReplica).Returns(false);
        string? capturedPattern = null;
        primaryServer.Setup(s => s.Keys(
                0,
                It.IsAny<RedisValue>(),
                It.IsAny<int>(),
                It.IsAny<long>(),
                It.IsAny<int>(),
                It.IsAny<CommandFlags>()))
            .Callback<int, RedisValue, int, long, int, CommandFlags>((_, pattern, _, _, _, _) => capturedPattern = pattern.ToString())
            .Returns([new RedisKey("matched-key")]);

        var replicaServer = new Mock<IServer>();
        replicaServer.SetupGet(s => s.IsReplica).Returns(true);

        var muxMock = new Mock<IConnectionMultiplexer>();
        muxMock.Setup(m => m.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(dbMock.Object);
        muxMock.Setup(m => m.GetEndPoints(It.IsAny<bool>())).Returns([primaryEndpoint, replicaEndpoint]);
        muxMock.Setup(m => m.GetServer(primaryEndpoint, It.IsAny<object>())).Returns(primaryServer.Object);
        muxMock.Setup(m => m.GetServer(replicaEndpoint, It.IsAny<object>())).Returns(replicaServer.Object);

        var service = new RedisCacheService(muxMock.Object);

        // Empty prefix must never scan or delete
        await service.RemoveByPrefixAsync(string.Empty);
        muxMock.Verify(m => m.GetEndPoints(It.IsAny<bool>()), Times.Never);

        // Glob metacharacters in prefix must be escaped before appending trailing '*'
        await service.RemoveByPrefixAsync("mq:t:a:*?[x]\\");
        capturedPattern.Should().Be(@"mq:t:a:\*\?\[x\]\\*");
        dbMock.Verify(d => d.KeyDeleteAsync(It.Is<RedisKey[]>(k => k.Length == 1 && k[0] == "matched-key"), It.IsAny<CommandFlags>()), Times.Once);
        replicaServer.Verify(s => s.Keys(
            It.IsAny<int>(), It.IsAny<RedisValue>(), It.IsAny<int>(),
            It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CommandFlags>()), Times.Never);
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 6. Redis / System.Text.Json Serialization Round-Trip (Unit 1)
    // ══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task RedisCacheService_RoundTripsAllCachedApplicationTypes_Losslessly()
    {
        var redisCache = CreateInMemoryBackedRedisCacheService();

        // 1. PagedResult<DoctorSummaryDto> (GetDoctorsBySpecialtyQuery)
        var docDto = new DoctorSummaryDto
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            FullName = "Dr. Sara Ali",
            Specialty = MedicalSpecialty.Cardiology,
            ConsultationFee = 250.50m,
            YearsOfExperience = 10,
            IsAvailable = true
        };
        var pagedDoctors = PagedResult<DoctorSummaryDto>.Create([docDto], totalCount: 25, pageNumber: 2, pageSize: 10);
        await redisCache.SetAsync("k:doctors", pagedDoctors, TimeSpan.FromMinutes(10));
        var rtDoctors = await redisCache.GetAsync<PagedResult<DoctorSummaryDto>>("k:doctors");
        rtDoctors.Should().NotBeNull();
        rtDoctors!.TotalCount.Should().Be(25);
        rtDoctors.PageNumber.Should().Be(2);
        rtDoctors.PageSize.Should().Be(10);
        rtDoctors.TotalPages.Should().Be(3);
        rtDoctors.HasNextPage.Should().BeTrue();
        rtDoctors.HasPreviousPage.Should().BeTrue();
        rtDoctors.Items.Should().ContainSingle();
        rtDoctors.Items[0].Should().BeEquivalentTo(docDto);

        // 2. PagedResult<PatientSummaryDto> (SearchPatientsQuery)
        var patDto = new PatientSummaryDto
        {
            Id = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            FullName = "Ahmed Hassan",
            NationalId = "29001011234567",
            MedicalRecordNumber = "MRN-20261214-ABCD",
            Phone = "01012345678",
            DateOfBirth = new DateOnly(1990, 1, 15),
            BloodType = BloodType.OPos,
            LastVisitDate = new DateTime(2026, 12, 1, 10, 30, 0, DateTimeKind.Utc),
            IsActive = true
        };
        var pagedPatients = PagedResult<PatientSummaryDto>.Create([patDto], totalCount: 1, pageNumber: 1, pageSize: 20);
        await redisCache.SetAsync("k:patients", pagedPatients, TimeSpan.FromMinutes(2));
        var rtPatients = await redisCache.GetAsync<PagedResult<PatientSummaryDto>>("k:patients");
        rtPatients.Should().NotBeNull();
        rtPatients!.TotalCount.Should().Be(1);
        rtPatients.PageNumber.Should().Be(1);
        rtPatients.PageSize.Should().Be(20);
        rtPatients.TotalPages.Should().Be(1);
        rtPatients.HasNextPage.Should().BeFalse();
        rtPatients.HasPreviousPage.Should().BeFalse();
        rtPatients.Items.Should().ContainSingle();
        rtPatients.Items[0].Should().BeEquivalentTo(patDto);

        // 3. List<AppointmentListItemDto> (GetTodaysAppointmentsQuery)
        var apptItems = new List<AppointmentListItemDto>
        {
            new()
            {
                Id = Guid.Parse("33333333-3333-3333-3333-333333333333"),
                VisitId = Guid.Parse("44444444-4444-4444-4444-444444444444"),
                PatientName = "Ahmed Hassan",
                PatientMrn = "MRN-20261214-ABCD",
                DoctorName = "Dr. Sara Ali",
                DoctorSpecialty = "Cardiology",
                ScheduledAt = new DateTime(2026, 12, 14, 9, 30, 0, DateTimeKind.Utc),
                Status = "Scheduled",
                Type = "InPerson",
                Priority = "Routine",
                Reason = "Annual checkup"
            },
            new()
            {
                Id = Guid.Parse("33333333-3333-3333-3333-333333333334"),
                VisitId = null,
                PatientName = "Mona Youssef",
                PatientMrn = "MRN-20261214-EFGH",
                DoctorName = "Dr. Sara Ali",
                DoctorSpecialty = "Cardiology",
                ScheduledAt = new DateTime(2026, 12, 14, 11, 0, 0, DateTimeKind.Utc),
                Status = "Confirmed",
                Type = "FollowUp",
                Priority = "Urgent",
                Reason = null
            }
        };
        await redisCache.SetAsync("k:today", apptItems, TimeSpan.FromMinutes(1));
        var rtToday = await redisCache.GetAsync<List<AppointmentListItemDto>>("k:today");
        rtToday.Should().NotBeNull();
        rtToday.Should().BeEquivalentTo(apptItems);

        // 4. DoctorAvailabilityDto (GetDoctorAvailabilityQuery) — with shift and without shift
        var availDto = new DoctorAvailabilityDto
        {
            DoctorId = SharedDoctorId,
            Date = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc),
            WorkingShift = new WorkingShiftDto
            {
                DayOfWeek = DayOfWeek.Monday,
                StartTime = new TimeOnly(9, 0),
                EndTime = new TimeOnly(12, 0),
                SlotDurationMinutes = 30
            },
            Slots =
            [
                new AvailableSlotDto { Time = new TimeOnly(9, 0), IsBooked = false },
                new AvailableSlotDto { Time = new TimeOnly(9, 30), IsBooked = true }
            ]
        };
        await redisCache.SetAsync("k:avail", availDto, TimeSpan.FromMinutes(5));
        var rtAvail = await redisCache.GetAsync<DoctorAvailabilityDto>("k:avail");
        rtAvail.Should().NotBeNull();
        rtAvail.Should().BeEquivalentTo(availDto);

        var emptyAvail = new DoctorAvailabilityDto
        {
            DoctorId = SharedDoctorId,
            Date = new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc),
            WorkingShift = null,
            Slots = []
        };
        await redisCache.SetAsync("k:avail:empty", emptyAvail, TimeSpan.FromMinutes(5));
        var rtEmptyAvail = await redisCache.GetAsync<DoctorAvailabilityDto>("k:avail:empty");
        rtEmptyAvail.Should().BeEquivalentTo(emptyAvail);

        // 5. int (PatientLoginCommand attempt counter)
        await redisCache.SetAsync("k:attempts", 4, TimeSpan.FromMinutes(15));
        (await redisCache.GetAsync<int>("k:attempts")).Should().Be(4);

        // 6. TenantCacheEntry (TenantResolutionMiddleware snapshot)
        var tenantEntry = new TenantCacheEntry
        {
            TenantId = TenantA,
            TenantSlug = "clinic-alpha",
            IsActive = true,
            TrialEndsAt = DateTime.UtcNow.AddDays(10),
            SubscriptionEndsAt = null
        };
        await redisCache.SetAsync("k:tenant", tenantEntry, TimeSpan.FromMinutes(5));
        var rtTenant = await redisCache.GetAsync<TenantCacheEntry>("k:tenant");
        rtTenant.Should().NotBeNull();
        rtTenant.Should().BeEquivalentTo(tenantEntry);
        rtTenant!.CanAccess().Should().BeTrue();
    }

    [Fact]
    public void PagedResult_JsonDeserialization_HandlesEmptyNullItemsZeroPageSizeAndCamelCase()
    {
        // Empty list round-trip
        var empty = PagedResult<DoctorSummaryDto>.Create([], 0, 1, 10);
        var emptyRt = JsonSerializer.Deserialize<PagedResult<DoctorSummaryDto>>(JsonSerializer.Serialize(empty));
        emptyRt.Should().NotBeNull();
        emptyRt!.Items.Should().BeEmpty();
        emptyRt.TotalCount.Should().Be(0);
        emptyRt.TotalPages.Should().Be(0);

        // Null Items in JSON payload should coerce safely to empty list (non-null)
        const string nullItemsJson = """{"Items":null,"TotalCount":0,"PageNumber":1,"PageSize":0}""";
        var nullItemsRt = JsonSerializer.Deserialize<PagedResult<PatientSummaryDto>>(nullItemsJson);
        nullItemsRt.Should().NotBeNull();
        nullItemsRt!.Items.Should().NotBeNull().And.BeEmpty();
        nullItemsRt.TotalPages.Should().Be(0);

        // CamelCase serialization (ASP.NET Core default JSON naming policy)
        var camelOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var sample = PagedResult<PatientSummaryDto>.Create(
            [new PatientSummaryDto { Id = Guid.NewGuid(), FullName = "Laila", Phone = "01012345678", IsActive = true }],
            totalCount: 3,
            pageNumber: 1,
            pageSize: 2);
        var camelJson = JsonSerializer.Serialize(sample, camelOptions);
        var camelRt = JsonSerializer.Deserialize<PagedResult<PatientSummaryDto>>(camelJson, camelOptions);
        camelRt.Should().NotBeNull();
        camelRt!.TotalCount.Should().Be(3);
        camelRt.TotalPages.Should().Be(2);
        camelRt.HasNextPage.Should().BeTrue();
        camelRt.Items.Should().ContainSingle(p => p.FullName == "Laila");
    }

    [Fact]
    public async Task GetDoctorsBySpecialtyAndSearchPatients_CacheHitViaRedisCacheService_Succeeds()
    {
        var redisCache = CreateInMemoryBackedRedisCacheService();
        var currentUser = new MutableCurrentUserService(TenantA);

        var docA = CreateDoctor(TenantA, "Nour", "Cardio", MedicalSpecialty.Cardiology, "LIC-R1");
        var patA = CreatePatient(TenantA, "Kareem", "Mansour", "29001011234569");

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Doctors.GetBySpecialtyAsync(MedicalSpecialty.Cardiology)).ReturnsAsync([docA]);
        uow.Setup(u => u.Patients.SearchAsync("Kareem", 1, 20))
            .ReturnsAsync(new DomainPagedResult([patA], 1, 1, 20));

        var doctorHandler = new GetDoctorsBySpecialtyQueryHandler(uow.Object, CreateDoctorMapperMock().Object, redisCache, currentUser);
        var patientHandler = new SearchPatientsQueryHandler(uow.Object, CreatePatientMapperMock().Object, redisCache, currentUser);

        // First call: cache miss -> serializes PagedResult<T> to Redis JSON
        var docMiss = await doctorHandler.Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.Cardiology, 1, 10), CancellationToken.None);
        // Second call: cache hit -> deserializes PagedResult<DoctorSummaryDto> from Redis JSON
        var docHit = await doctorHandler.Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.Cardiology, 1, 10), CancellationToken.None);

        docMiss.IsSuccess.Should().BeTrue();
        docHit.IsSuccess.Should().BeTrue();
        docHit.Value!.Items.Should().ContainSingle(d => d.Id == docA.Id && d.FullName == docA.PersonName.FullName);
        uow.Verify(u => u.Doctors.GetBySpecialtyAsync(MedicalSpecialty.Cardiology), Times.Once);

        // First call: cache miss -> serializes PagedResult<PatientSummaryDto> to Redis JSON
        var patMiss = await patientHandler.Handle(new SearchPatientsQuery("Kareem", 1, 20), CancellationToken.None);
        // Second call: cache hit -> deserializes PagedResult<PatientSummaryDto> from Redis JSON
        var patHit = await patientHandler.Handle(new SearchPatientsQuery("Kareem", 1, 20), CancellationToken.None);

        patMiss.IsSuccess.Should().BeTrue();
        patHit.IsSuccess.Should().BeTrue();
        patHit.Value!.Items.Should().ContainSingle(p => p.Id == patA.Id && p.FullName == patA.PersonName.FullName);
        uow.Verify(u => u.Patients.SearchAsync("Kareem", 1, 20), Times.Once);
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 7. Generation Tokens, Concurrency, Failure Modes & Multi-Instance (Unit 2)
    // ══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task GenerationTokens_NormalCacheMissAndHit_UsesConsistentGenerationAcrossAllFourConsumers()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(TenantA);
        var targetDate = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);

        var apptA = CreateAppointment(TenantA, SharedDoctorId, DateTime.UtcNow.Date.AddHours(9), "Checkup");
        var docA = CreateDoctorWithShift(TenantA, SharedDoctorId, targetDate.DayOfWeek, new TimeOnly(9, 0), new TimeOnly(10, 0), 30);
        var patA = CreatePatient(TenantA, "Youssef", "Adel", "29001011234570");

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Appointments.GetByDateRangeAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([apptA]);
        uow.Setup(u => u.ClinicalVisits.GetVisitIdsByAppointmentIdsAsync(
                It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, Guid>());
        uow.Setup(u => u.Doctors.GetBySpecialtyAsync(MedicalSpecialty.GeneralPractice)).ReturnsAsync([docA]);
        uow.Setup(u => u.Patients.SearchAsync("Youssef", 1, 20)).ReturnsAsync(new DomainPagedResult([patA], 1, 1, 20));
        uow.Setup(u => u.Doctors.GetByIdAsync(SharedDoctorId)).ReturnsAsync(docA);
        uow.Setup(u => u.Appointments.GetDoctorScheduleAsync(SharedDoctorId, targetDate)).ReturnsAsync([]);

        var todayHandler = new GetTodaysAppointmentsQueryHandler(uow.Object, cache, currentUser);
        var docHandler = new GetDoctorsBySpecialtyQueryHandler(uow.Object, CreateDoctorMapperMock().Object, cache, currentUser);
        var patHandler = new SearchPatientsQueryHandler(uow.Object, CreatePatientMapperMock().Object, cache, currentUser);
        var availHandler = new GetDoctorAvailabilityQueryHandler(uow.Object, CreateDoctorMapperMock().Object, cache, currentUser);

        // Miss then hit on all 4 consumers
        (await todayHandler.Handle(new GetTodaysAppointmentsQuery(null), CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await todayHandler.Handle(new GetTodaysAppointmentsQuery(null), CancellationToken.None)).IsSuccess.Should().BeTrue();

        (await docHandler.Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.GeneralPractice, 1, 10), CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await docHandler.Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.GeneralPractice, 1, 10), CancellationToken.None)).IsSuccess.Should().BeTrue();

        (await patHandler.Handle(new SearchPatientsQuery("Youssef", 1, 20), CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await patHandler.Handle(new SearchPatientsQuery("Youssef", 1, 20), CancellationToken.None)).IsSuccess.Should().BeTrue();

        (await availHandler.Handle(new GetDoctorAvailabilityQuery(SharedDoctorId, targetDate), CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await availHandler.Handle(new GetDoctorAvailabilityQuery(SharedDoctorId, targetDate), CancellationToken.None)).IsSuccess.Should().BeTrue();

        // Each repository read was invoked exactly once (second request hit active generation)
        uow.Verify(u => u.Appointments.GetByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, It.IsAny<CancellationToken>()), Times.Once);
        uow.Verify(u => u.Doctors.GetBySpecialtyAsync(MedicalSpecialty.GeneralPractice), Times.Once);
        uow.Verify(u => u.Patients.SearchAsync("Youssef", 1, 20), Times.Once);
        uow.Verify(u => u.Doctors.GetByIdAsync(SharedDoctorId), Times.Once);
    }

    [Fact]
    public async Task GenerationTokens_InvalidationAdvancesOnlyTargetScopeGeneration()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var date1 = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);
        var date2 = new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc);

        TenantScopedCacheKeys.TryTodaysAppointmentsGenerationKey(TenantA, out var gToday).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorsBySpecialtyGenerationKey(TenantA, out var gDoc).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientSearchGenerationKey(TenantA, out var gPat).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorAvailabilityDoctorGenerationKey(TenantA, SharedDoctorId, out var gAvailDoc).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorAvailabilityDateGenerationKey(TenantA, SharedDoctorId, date1, out var gAvailD1).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorAvailabilityDateGenerationKey(TenantA, SharedDoctorId, date2, out var gAvailD2).Should().BeTrue();

        var todayBefore = await cache.GetGenerationAsync(gToday);
        var docBefore = await cache.GetGenerationAsync(gDoc);
        var patBefore = await cache.GetGenerationAsync(gPat);
        var availDocBefore = await cache.GetGenerationAsync(gAvailDoc);
        var availD1Before = await cache.GetGenerationAsync(gAvailD1);
        var availD2Before = await cache.GetGenerationAsync(gAvailD2);

        await cache.InvalidateTodaysAppointmentsAsync(TenantA);
        (await cache.GetGenerationAsync(gToday)).Should().NotBe(todayBefore);
        (await cache.GetGenerationAsync(gDoc)).Should().Be(docBefore);
        (await cache.GetGenerationAsync(gPat)).Should().Be(patBefore);

        await cache.InvalidateDoctorsBySpecialtyAsync(TenantA);
        (await cache.GetGenerationAsync(gDoc)).Should().NotBe(docBefore);
        (await cache.GetGenerationAsync(gPat)).Should().Be(patBefore);

        await cache.InvalidatePatientSearchAsync(TenantA);
        (await cache.GetGenerationAsync(gPat)).Should().NotBe(patBefore);

        // Date-scoped invalidation advances date1 ONLY (date2 and doctor-level generation stay intact)
        await cache.InvalidateDoctorAvailabilityAsync(TenantA, SharedDoctorId, date1);
        (await cache.GetGenerationAsync(gAvailD1)).Should().NotBe(availD1Before);
        (await cache.GetGenerationAsync(gAvailD2)).Should().Be(availD2Before);
        (await cache.GetGenerationAsync(gAvailDoc)).Should().Be(availDocBefore);

        // Doctor-scoped invalidation advances doctor-level generation (affecting all dates for that doctor)
        await cache.InvalidateDoctorAvailabilityForDoctorAsync(TenantA, SharedDoctorId);
        (await cache.GetGenerationAsync(gAvailDoc)).Should().NotBe(availDocBefore);
    }

    [Fact]
    public async Task StaleRepopulationRace_InFlightReaderHoldingOldGeneration_CannotPopulateActiveCache()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(TenantA);

        var oldPatient = CreatePatient(TenantA, "Salma", "Old", "29001011234571");
        var newPatient = CreatePatient(TenantA, "Salma", "Fresh", "29001011234572");

        var dbEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowOldReadToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int searchCallCount = 0;

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Patients.SearchAsync("Salma", 1, 20))
            .Returns(async () =>
            {
                var call = Interlocked.Increment(ref searchCallCount);
                if (call == 1)
                {
                    dbEntered.TrySetResult();
                    await allowOldReadToFinish.Task;
                    return new DomainPagedResult([oldPatient], 1, 1, 20);
                }

                return new DomainPagedResult([oldPatient, newPatient], 2, 1, 20);
            });

        var searchHandler = new SearchPatientsQueryHandler(uow.Object, CreatePatientMapperMock().Object, cache, currentUser);

        TenantScopedCacheKeys.TryPatientSearchGenerationKey(TenantA, out var genKey).Should().BeTrue();
        var genBefore = await cache.GetGenerationAsync(genKey);

        // 1. Request A starts reading with generation G1 and pauses inside DB query
        var requestA = searchHandler.Handle(new SearchPatientsQuery("Salma", 1, 20), CancellationToken.None);
        await dbEntered.Task;

        // 2. Request B commits new data and invalidates -> generation advances G1 -> G2
        await cache.InvalidatePatientSearchAsync(TenantA);
        var genAfter = await cache.GetGenerationAsync(genKey);
        genAfter.Should().NotBe(genBefore);

        // 3. Release Request A: it finishes with stale [oldPatient]
        allowOldReadToFinish.TrySetResult();
        var resA = await requestA;
        resA.IsSuccess.Should().BeTrue();
        resA.Value!.TotalCount.Should().Be(1);

        // 4. Request A must NOT have populated active generation G2 (nor even written old G1 due to pre-write check)
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "Salma", 1, 20, genBefore, out var oldKey).Should().BeTrue();
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "Salma", 1, 20, genAfter, out var activeKey).Should().BeTrue();
        (await cache.GetAsync<PagedResult<PatientSummaryDto>>(oldKey)).Should().BeNull();
        (await cache.GetAsync<PagedResult<PatientSummaryDto>>(activeKey)).Should().BeNull();

        // 5. Even if a racing write bypassed pre-write check and wrote directly to oldKey, active G2 stays clean
        await cache.SetAsync(oldKey, resA.Value, TimeSpan.FromMinutes(2));

        // 6. Request C queries active generation G2 -> cache miss -> loads fresh [oldPatient, newPatient]
        var resC = await searchHandler.Handle(new SearchPatientsQuery("Salma", 1, 20), CancellationToken.None);
        resC.IsSuccess.Should().BeTrue();
        resC.Value!.TotalCount.Should().Be(2);
        resC.Value.Items.Should().Contain(p => p.Id == newPatient.Id);

        // 7. Request D hits active generation G2 cache with fresh data (no 3rd DB call)
        var resD = await searchHandler.Handle(new SearchPatientsQuery("Salma", 1, 20), CancellationToken.None);
        resD.Value!.TotalCount.Should().Be(2);
        searchCallCount.Should().Be(2);
    }

    [Fact]
    public async Task GenerationTokens_TwoTenantsNeverShareGenerationStateOrCachedData()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(TenantA);

        var docA1 = CreateDoctor(TenantA, "Amr", "V1", MedicalSpecialty.Dermatology, "LIC-TA1");
        var docA2 = CreateDoctor(TenantA, "Amr", "V2", MedicalSpecialty.Dermatology, "LIC-TA2");
        var docB1 = CreateDoctor(TenantB, "Bassem", "Only", MedicalSpecialty.Dermatology, "LIC-TB1");

        var tenantADoctors = new List<Doctor> { docA1 };
        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Doctors.GetBySpecialtyAsync(MedicalSpecialty.Dermatology))
            .ReturnsAsync(() => currentUser.TenantId == TenantA ? tenantADoctors.ToList() : [docB1]);

        var handler = new GetDoctorsBySpecialtyQueryHandler(uow.Object, CreateDoctorMapperMock().Object, cache, currentUser);

        // Warm both tenants
        (await handler.Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.Dermatology, 1, 10), CancellationToken.None))
            .Value!.TotalCount.Should().Be(1);
        currentUser.TenantId = TenantB;
        (await handler.Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.Dermatology, 1, 10), CancellationToken.None))
            .Value!.TotalCount.Should().Be(1);

        TenantScopedCacheKeys.TryDoctorsBySpecialtyGenerationKey(TenantA, out var gKeyA).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorsBySpecialtyGenerationKey(TenantB, out var gKeyB).Should().BeTrue();
        var genABefore = await cache.GetGenerationAsync(gKeyA);
        var genBBefore = await cache.GetGenerationAsync(gKeyB);
        genABefore.Should().NotBe(genBBefore);

        // Mutate & advance Tenant A only
        tenantADoctors.Add(docA2);
        await cache.InvalidateDoctorsBySpecialtyAsync(TenantA);

        (await cache.GetGenerationAsync(gKeyA)).Should().NotBe(genABefore);
        (await cache.GetGenerationAsync(gKeyB)).Should().Be(genBBefore);

        // Tenant A fetches fresh data; Tenant B still hits its untouched cache (0 extra DB calls for B)
        currentUser.TenantId = TenantA;
        (await handler.Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.Dermatology, 1, 10), CancellationToken.None))
            .Value!.TotalCount.Should().Be(2);

        currentUser.TenantId = TenantB;
        (await handler.Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.Dermatology, 1, 10), CancellationToken.None))
            .Value!.TotalCount.Should().Be(1);

        // 3 total DB calls: A initial, B initial, A post-invalidation (B repeat was a cache hit)
        uow.Verify(u => u.Doctors.GetBySpecialtyAsync(MedicalSpecialty.Dermatology), Times.Exactly(3));
    }

    [Fact]
    public async Task GenerationTokens_ConcurrentReadsAndInvalidations_NeverLeaveActiveGenerationStale()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(TenantA);
        var targetDate = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);

        var docV1 = CreateDoctorWithShift(TenantA, SharedDoctorId, targetDate.DayOfWeek, new TimeOnly(9, 0), new TimeOnly(10, 0), 30);
        var docV2 = CreateDoctorWithShift(TenantA, SharedDoctorId, targetDate.DayOfWeek, new TimeOnly(14, 0), new TimeOnly(15, 0), 30);

        const int staleReaderCount = 6;
        using var allStaleReadersInDb = new CountdownEvent(staleReaderCount);
        var releaseStaleReaders = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int dbVersion = 1; // 1 = old shift (09:00), 2 = new shift (14:00)

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Doctors.GetByIdAsync(SharedDoctorId))
            .Returns(async () =>
            {
                if (Volatile.Read(ref dbVersion) == 1)
                {
                    if (allStaleReadersInDb.CurrentCount > 0)
                        allStaleReadersInDb.Signal();
                    await releaseStaleReaders.Task;
                    return docV1;
                }

                return docV2;
            });
        uow.Setup(u => u.Appointments.GetDoctorScheduleAsync(SharedDoctorId, targetDate)).ReturnsAsync([]);

        var handler = new GetDoctorAvailabilityQueryHandler(uow.Object, CreateDoctorMapperMock().Object, cache, currentUser);

        // Launch 6 concurrent readers while DB is still at V1
        var readerTasks = Enumerable.Range(0, staleReaderCount)
            .Select(_ => Task.Run(() => handler.Handle(new GetDoctorAvailabilityQuery(SharedDoctorId, targetDate), CancellationToken.None)))
            .ToArray();

        // Wait deterministically until all 6 readers are inside the DB call holding generation G1
        allStaleReadersInDb.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();

        // Flip DB to V2 and run concurrent doctor + date invalidations
        Volatile.Write(ref dbVersion, 2);
        await Task.WhenAll(
            cache.InvalidateDoctorAvailabilityForDoctorAsync(TenantA, SharedDoctorId),
            cache.InvalidateDoctorAvailabilityAsync(TenantA, SharedDoctorId, targetDate));

        // Release all 6 stale readers simultaneously
        releaseStaleReaders.TrySetResult();
        var staleResults = await Task.WhenAll(readerTasks);
        staleResults.Should().OnlyContain(r => r.IsSuccess);

        // Post-invalidation read MUST see V2 (14:00, 14:30) and never V1 (09:00, 09:30)
        var fresh = await handler.Handle(new GetDoctorAvailabilityQuery(SharedDoctorId, targetDate), CancellationToken.None);
        fresh.IsSuccess.Should().BeTrue();
        fresh.Value!.Slots.Select(s => s.Time).Should().ContainInOrder(new TimeOnly(14, 0), new TimeOnly(14, 30));

        // Subsequent cached read also returns V2
        var cachedFresh = await handler.Handle(new GetDoctorAvailabilityQuery(SharedDoctorId, targetDate), CancellationToken.None);
        cachedFresh.Value!.Slots.Select(s => s.Time).Should().ContainInOrder(new TimeOnly(14, 0), new TimeOnly(14, 30));
    }

    [Fact]
    public async Task GenerationStoreFailure_ReadBypassesCacheSafely_AndAdvanceFailureSurfaces()
    {
        var currentUser = new MutableCurrentUserService(TenantA);
        var targetDate = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);
        var doc = CreateDoctorWithShift(TenantA, SharedDoctorId, targetDate.DayOfWeek, new TimeOnly(9, 0), new TimeOnly(10, 0), 30);

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Appointments.GetByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        uow.Setup(u => u.ClinicalVisits.GetVisitIdsByAppointmentIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, Guid>());
        uow.Setup(u => u.Doctors.GetBySpecialtyAsync(MedicalSpecialty.Cardiology)).ReturnsAsync([doc]);
        uow.Setup(u => u.Patients.SearchAsync("FailSafe", 1, 20)).ReturnsAsync(new DomainPagedResult([], 0, 1, 20));
        uow.Setup(u => u.Doctors.GetByIdAsync(SharedDoctorId)).ReturnsAsync(doc);
        uow.Setup(u => u.Appointments.GetDoctorScheduleAsync(SharedDoctorId, targetDate)).ReturnsAsync([]);

        // Case A: Generation store fails on read -> all 4 consumers bypass cache (0 GetAsync/SetAsync calls)
        var failingReadCache = new Mock<ICacheService>(MockBehavior.Strict);
        failingReadCache.Setup(c => c.GetGenerationAsync(It.IsAny<string>()))
            .ThrowsAsync(new InvalidOperationException("Generation store unavailable"));

        (await new GetTodaysAppointmentsQueryHandler(uow.Object, failingReadCache.Object, currentUser)
            .Handle(new GetTodaysAppointmentsQuery(null), CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await new GetDoctorsBySpecialtyQueryHandler(uow.Object, CreateDoctorMapperMock().Object, failingReadCache.Object, currentUser)
            .Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.Cardiology, 1, 10), CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await new SearchPatientsQueryHandler(uow.Object, CreatePatientMapperMock().Object, failingReadCache.Object, currentUser)
            .Handle(new SearchPatientsQuery("FailSafe", 1, 20), CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await new GetDoctorAvailabilityQueryHandler(uow.Object, CreateDoctorMapperMock().Object, failingReadCache.Object, currentUser)
            .Handle(new GetDoctorAvailabilityQuery(SharedDoctorId, targetDate), CancellationToken.None)).IsSuccess.Should().BeTrue();

        // Case B: Generation store succeeds initially, then fails on pre-write check -> DB data returned, SetAsync NOT called
        int genCalls = 0;
        var failingPreWriteCache = new Mock<ICacheService>(MockBehavior.Strict);
        failingPreWriteCache.Setup(c => c.GetGenerationAsync(It.IsAny<string>()))
            .Returns(() => Interlocked.Increment(ref genCalls) == 1
                ? Task.FromResult("gen-ok")
                : Task.FromException<string>(new TimeoutException("Store timeout during pre-write check")));
        failingPreWriteCache.Setup(c => c.GetAsync<PagedResult<PatientSummaryDto>>(It.IsAny<string>()))
            .ReturnsAsync((PagedResult<PatientSummaryDto>?)null);

        var preWriteRes = await new SearchPatientsQueryHandler(uow.Object, CreatePatientMapperMock().Object, failingPreWriteCache.Object, currentUser)
            .Handle(new SearchPatientsQuery("FailSafe", 1, 20), CancellationToken.None);
        preWriteRes.IsSuccess.Should().BeTrue();

        // Case C: Raw AdvanceGenerationAsync still surfaces store failure (strict contract),
        // while post-commit InvalidatePatientSearchAsync absorbs & logs the warning cleanly (Unit 6).
        var failingAdvanceCache = new Mock<ICacheService>(MockBehavior.Strict);
        failingAdvanceCache.Setup(c => c.AdvanceGenerationAsync(It.IsAny<string>()))
            .ThrowsAsync(new TimeoutException("Redis unavailable during advance"));

        TenantScopedCacheKeys.TryPatientSearchGenerationKey(TenantA, out var patGenKey).Should().BeTrue();
        var rawAct = () => failingAdvanceCache.Object.AdvanceGenerationAsync(patGenKey);
        await rawAct.Should().ThrowAsync<TimeoutException>().WithMessage("*advance*");

        var logger = new RecordingLogger();
        await failingAdvanceCache.Object.InvalidatePatientSearchAsync(TenantA, logger);
        logger.Warnings.Should().ContainSingle(w => w.Contains(patGenKey, StringComparison.Ordinal));
    }

    [Fact]
    public async Task MultiInstanceBehavior_MemoryCacheIsProcessLocalOnly_WhileSharedRedisStoreSynchronizesInstances()
    {
        var currentUser = new MutableCurrentUserService(TenantA);
        var patV1 = CreatePatient(TenantA, "Hossam", "V1", "29001011234573");
        var patV2 = CreatePatient(TenantA, "Hossam", "V2", "29001011234574");

        // ── Part 1: Two MemoryCacheService instances (explicitly demonstrates limitation) ──
        using var mem1 = new MemoryCache(new MemoryCacheOptions());
        using var mem2 = new MemoryCache(new MemoryCacheOptions());
        var instance1Mem = new MemoryCacheService(mem1);
        var instance2Mem = new MemoryCacheService(mem2);

        int memDbVersion = 1;
        var memUow = new Mock<IUnitOfWork>();
        memUow.Setup(u => u.Patients.SearchAsync("Hossam", 1, 20))
            .ReturnsAsync(() => Volatile.Read(ref memDbVersion) == 1
                ? new DomainPagedResult([patV1], 1, 1, 20)
                : new DomainPagedResult([patV1, patV2], 2, 1, 20));

        var instance1MemHandler = new SearchPatientsQueryHandler(memUow.Object, CreatePatientMapperMock().Object, instance1Mem, currentUser);

        // Instance 1 caches V1 under Instance 1's local generation
        (await instance1MemHandler.Handle(new SearchPatientsQuery("Hossam", 1, 20), CancellationToken.None))
            .Value!.TotalCount.Should().Be(1);

        // Instance 2 writes V2 and advances ONLY Instance 2's local generation
        Volatile.Write(ref memDbVersion, 2);
        await instance2Mem.InvalidatePatientSearchAsync(TenantA);

        // DOCUMENTED LIMITATION: Instance 1 still sees stale V1 because MemoryCacheService is process-local
        var staleOnInstance1 = await instance1MemHandler.Handle(new SearchPatientsQuery("Hossam", 1, 20), CancellationToken.None);
        staleOnInstance1.Value!.TotalCount.Should().Be(1);

        // ── Part 2: Two RedisCacheService instances sharing one central backing store (in-memory IDatabase double) ──
        var sharedStore = new ConcurrentDictionary<string, RedisValue>(StringComparer.Ordinal);
        var instance1Redis = CreateInMemoryBackedRedisCacheService(sharedStore);
        var instance2Redis = CreateInMemoryBackedRedisCacheService(sharedStore);

        var dbEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOldRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int redisDbVersion = 1;

        var redisUow = new Mock<IUnitOfWork>();
        redisUow.Setup(u => u.Patients.SearchAsync("Hossam", 1, 20))
            .Returns(async () =>
            {
                if (Volatile.Read(ref redisDbVersion) == 1)
                {
                    dbEntered.TrySetResult();
                    await releaseOldRead.Task;
                    return new DomainPagedResult([patV1], 1, 1, 20);
                }

                return new DomainPagedResult([patV1, patV2], 2, 1, 20);
            });

        var instance1RedisHandler = new SearchPatientsQueryHandler(redisUow.Object, CreatePatientMapperMock().Object, instance1Redis, currentUser);
        var instance2RedisHandler = new SearchPatientsQueryHandler(redisUow.Object, CreatePatientMapperMock().Object, instance2Redis, currentUser);

        // Instance 1 starts reading V1 and pauses inside DB
        var inFlightOnInstance1 = instance1RedisHandler.Handle(new SearchPatientsQuery("Hossam", 1, 20), CancellationToken.None);
        await dbEntered.Task;

        // Instance 2 commits V2 and advances shared generation
        Volatile.Write(ref redisDbVersion, 2);
        await instance2Redis.InvalidatePatientSearchAsync(TenantA);

        // Release Instance 1's stale read — it must not pollute the shared active generation
        releaseOldRead.TrySetResult();
        await inFlightOnInstance1;

        // Instance 1 misses old generation and populates shared active generation with fresh V2
        (await instance1RedisHandler.Handle(new SearchPatientsQuery("Hossam", 1, 20), CancellationToken.None))
            .Value!.TotalCount.Should().Be(2);
        // Instance 2 reads from the SAME shared generation and gets a cache hit (no 3rd DB call)
        (await instance2RedisHandler.Handle(new SearchPatientsQuery("Hossam", 1, 20), CancellationToken.None))
            .Value!.TotalCount.Should().Be(2);

        redisUow.Verify(u => u.Patients.SearchAsync("Hossam", 1, 20), Times.Exactly(2));
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 8. Bounded MemoryCache Generation Lifecycle (Unit 2.1)
    // ══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task MemoryCacheGenerations_HaveBoundedLifecycle_UnderTtlExpirationAndCapacityCap()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
        using var memoryCache1 = new MemoryCache(new MemoryCacheOptions());
        var ttlCache = new MemoryCacheService(memoryCache1, clock, TimeSpan.FromMinutes(30), maxGenerationEntries: 100);

        // Part A: 50 doctor-date generation keys created at t=0
        var baseDate = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 50; i++)
        {
            TenantScopedCacheKeys.TryDoctorAvailabilityDateGenerationKey(
                TenantA, SharedDoctorId, baseDate.AddDays(i), out var dateGenKey).Should().BeTrue();
            await ttlCache.GetGenerationAsync(dateGenKey);
        }
        ttlCache.TrackedGenerationCount.Should().Be(50);

        // Advance clock past 30-minute idle TTL -> sweep reclaims all 50 expired doctor-date entries
        clock.Advance(TimeSpan.FromMinutes(31));
        TenantScopedCacheKeys.TryPatientSearchGenerationKey(TenantA, out var freshKey).Should().BeTrue();
        await ttlCache.GetGenerationAsync(freshKey);
        ttlCache.TrackedGenerationCount.Should().Be(1);

        // Part B: Hard capacity cap prevents unbounded growth even within a single TTL window
        using var memoryCache2 = new MemoryCache(new MemoryCacheOptions());
        var cappedCache = new MemoryCacheService(memoryCache2, clock, TimeSpan.FromMinutes(30), maxGenerationEntries: 5);

        for (int i = 0; i < 25; i++)
        {
            TenantScopedCacheKeys.TryDoctorAvailabilityDateGenerationKey(
                TenantA, SharedDoctorId, baseDate.AddDays(i), out var dateGenKey).Should().BeTrue();
            await cappedCache.GetGenerationAsync(dateGenKey);
            cappedCache.TrackedGenerationCount.Should().BeLessOrEqualTo(5);
        }
    }

    [Fact]
    public async Task MemoryCacheGenerations_ExpiredOrEvictedGeneration_NeverReactivatesOldCachedValue()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        // Generation TTL (1 min) intentionally shorter than SearchPatientsQuery data TTL (2 min)
        // so old key(G1) remains LIVE in IMemoryCache when its generation expires or is evicted.
        var cache = new MemoryCacheService(memoryCache, clock, TimeSpan.FromMinutes(1), maxGenerationEntries: 3);
        var currentUser = new MutableCurrentUserService(TenantA);

        var patV1 = CreatePatient(TenantA, "Tarek", "V1", "29001011234581");
        var patV2 = CreatePatient(TenantA, "Tarek", "V2", "29001011234582");
        var patV3 = CreatePatient(TenantA, "Tarek", "V3", "29001011234583");
        int dbVersion = 1;

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Patients.SearchAsync("Tarek", 1, 20))
            .ReturnsAsync(() => Volatile.Read(ref dbVersion) switch
            {
                1 => new DomainPagedResult([patV1], 1, 1, 20),
                2 => new DomainPagedResult([patV1, patV2], 2, 1, 20),
                _ => new DomainPagedResult([patV1, patV2, patV3], 3, 1, 20)
            });

        var handler = new SearchPatientsQueryHandler(uow.Object, CreatePatientMapperMock().Object, cache, currentUser);
        TenantScopedCacheKeys.TryPatientSearchGenerationKey(TenantA, out var genKey).Should().BeTrue();

        // Warm V1 under G1
        var resV1 = await handler.Handle(new SearchPatientsQuery("Tarek", 1, 20), CancellationToken.None);
        resV1.Value!.TotalCount.Should().Be(1);
        var gen1 = await cache.GetGenerationAsync(genKey);
        TenantScopedCacheKeys.TryPatientSearch(TenantA, "Tarek", 1, 20, gen1, out var keyG1).Should().BeTrue();
        (await cache.GetAsync<PagedResult<PatientSummaryDto>>(keyG1)).Should().NotBeNull();

        // Subcase A: Generation expires via TTL while keyG1 is STILL alive in IMemoryCache
        Volatile.Write(ref dbVersion, 2);
        clock.Advance(TimeSpan.FromMinutes(2));

        // Prove keyG1 is STILL in IMemoryCache (test clock does not advance IMemoryCache's system clock)
        (await cache.GetAsync<PagedResult<PatientSummaryDto>>(keyG1)).Should().NotBeNull();

        // Query MUST rotate to strictly new G2 != G1 and return fresh V2 (never reactivating V1)
        var resV2 = await handler.Handle(new SearchPatientsQuery("Tarek", 1, 20), CancellationToken.None);
        resV2.Value!.TotalCount.Should().Be(2);
        var gen2 = await cache.GetGenerationAsync(genKey);
        gen2.Should().NotBe(gen1);

        TenantScopedCacheKeys.TryPatientSearch(TenantA, "Tarek", 1, 20, gen2, out var keyG2).Should().BeTrue();
        (await cache.GetAsync<PagedResult<PatientSummaryDto>>(keyG2)).Should().NotBeNull();

        // Subcase B: Generation entry evicted by hard capacity cap while keyG2 is STILL alive in IMemoryCache
        Volatile.Write(ref dbVersion, 3);
        var baseDate = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 6; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            TenantScopedCacheKeys.TryDoctorAvailabilityDateGenerationKey(
                TenantA, SharedDoctorId, baseDate.AddDays(i), out var floodKey).Should().BeTrue();
            await cache.GetGenerationAsync(floodKey);
        }

        // keyG2 is still in IMemoryCache, yet querying MUST rotate to strictly new G3 != G1, G2 and return V3
        (await cache.GetAsync<PagedResult<PatientSummaryDto>>(keyG2)).Should().NotBeNull();
        var resV3 = await handler.Handle(new SearchPatientsQuery("Tarek", 1, 20), CancellationToken.None);
        resV3.Value!.TotalCount.Should().Be(3);
        var gen3 = await cache.GetGenerationAsync(genKey);
        new[] { gen1, gen2, gen3 }.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task MemoryCacheGenerations_ConcurrentInvalidationAndExpiration_NeverReactivateStaleData()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache, clock, TimeSpan.FromMinutes(10), maxGenerationEntries: 50);
        var currentUser = new MutableCurrentUserService(TenantA);

        var patV1 = CreatePatient(TenantA, "Rami", "Old", "29001011234584");
        var patV2 = CreatePatient(TenantA, "Rami", "Fresh", "29001011234585");

        const int staleReaders = 5;
        using var readersInDb = new CountdownEvent(staleReaders);
        var releaseReaders = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int dbVersion = 1;

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Patients.SearchAsync("Rami", 1, 20))
            .Returns(async () =>
            {
                if (Volatile.Read(ref dbVersion) == 1)
                {
                    if (readersInDb.CurrentCount > 0)
                        readersInDb.Signal();
                    await releaseReaders.Task;
                    return new DomainPagedResult([patV1], 1, 1, 20);
                }

                return new DomainPagedResult([patV1, patV2], 2, 1, 20);
            });

        var handler = new SearchPatientsQueryHandler(uow.Object, CreatePatientMapperMock().Object, cache, currentUser);
        TenantScopedCacheKeys.TryPatientSearchGenerationKey(TenantA, out var genKey).Should().BeTrue();
        var genInitial = await cache.GetGenerationAsync(genKey);

        // Start 5 concurrent readers holding genInitial
        var readerTasks = Enumerable.Range(0, staleReaders)
            .Select(_ => Task.Run(() => handler.Handle(new SearchPatientsQuery("Rami", 1, 20), CancellationToken.None)))
            .ToArray();

        readersInDb.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();

        // Simultaneously expire generation via clock advance, update DB to V2, and race Advance + Get + Sweep
        Volatile.Write(ref dbVersion, 2);
        clock.Advance(TimeSpan.FromMinutes(15));

        var observedTokens = new ConcurrentBag<string>();
        using var startBarrier = new Barrier(4);
        var mutationTasks = new[]
        {
            Task.Run(async () => { startBarrier.SignalAndWait(); observedTokens.Add(await cache.AdvanceGenerationAsync(genKey)); }),
            Task.Run(async () => { startBarrier.SignalAndWait(); observedTokens.Add(await cache.AdvanceGenerationAsync(genKey)); }),
            Task.Run(async () => { startBarrier.SignalAndWait(); observedTokens.Add(await cache.GetGenerationAsync(genKey)); }),
            Task.Run(async () => { startBarrier.SignalAndWait(); await cache.GetGenerationAsync("mq:gen:sweep-trigger"); })
        };
        await Task.WhenAll(mutationTasks);

        // Release all 5 stale readers
        releaseReaders.TrySetResult();
        var staleResults = await Task.WhenAll(readerTasks);
        staleResults.Should().OnlyContain(r => r.IsSuccess);

        // Active generation MUST differ from genInitial and NEVER return stale V1
        var activeGen = await cache.GetGenerationAsync(genKey);
        activeGen.Should().NotBe(genInitial);
        observedTokens.Should().NotContain(genInitial);

        var postRace = await handler.Handle(new SearchPatientsQuery("Rami", 1, 20), CancellationToken.None);
        postRace.Value!.TotalCount.Should().Be(2);

        var postRaceCached = await handler.Handle(new SearchPatientsQuery("Rami", 1, 20), CancellationToken.None);
        postRaceCached.Value!.TotalCount.Should().Be(2);
    }

    [Fact]
    public async Task MemoryCacheGenerations_OldInFlightRequestAfterExpiration_CannotPopulateActiveGeneration()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache, clock, TimeSpan.FromMinutes(5), maxGenerationEntries: 50);
        var currentUser = new MutableCurrentUserService(TenantA);

        var oldAppt = CreateAppointment(TenantA, SharedDoctorId, DateTime.UtcNow.Date.AddHours(9), "Old Appointment");
        var freshAppt = CreateAppointment(TenantA, SharedDoctorId, DateTime.UtcNow.Date.AddHours(10), "Fresh Appointment");

        var dbEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOldRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int readCount = 0;

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Appointments.GetByDateRangeAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (Interlocked.Increment(ref readCount) == 1)
                {
                    dbEntered.TrySetResult();
                    await releaseOldRead.Task;
                    return [oldAppt];
                }

                return [oldAppt, freshAppt];
            });
        uow.Setup(u => u.ClinicalVisits.GetVisitIdsByAppointmentIdsAsync(
                It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, Guid>());

        var handler = new GetTodaysAppointmentsQueryHandler(uow.Object, cache, currentUser);

        // Request A reads G1 and pauses inside DB
        var requestA = handler.Handle(new GetTodaysAppointmentsQuery(null), CancellationToken.None);
        await dbEntered.Task;

        // Generation G1 expires and is swept before Request A finishes
        clock.Advance(TimeSpan.FromMinutes(10));
        await cache.GetGenerationAsync("mq:gen:unrelated-sweep");

        // Release Request A -> SetIfGenerationMatchesAsync observes new G2 != G1 and aborts caching stale data
        releaseOldRead.TrySetResult();
        var resA = await requestA;
        resA.Value!.Should().ContainSingle(a => a.Id == oldAppt.Id);

        // Request B queries active generation -> cache miss -> loads fresh 2 appointments
        var resB = await handler.Handle(new GetTodaysAppointmentsQuery(null), CancellationToken.None);
        resB.Value!.Should().HaveCount(2);
        resB.Value.Should().Contain(a => a.Id == freshAppt.Id);
        readCount.Should().Be(2);
    }

    [Fact]
    public async Task MemoryCacheGenerations_TenantsRemainIsolated_AfterGenerationExpiration()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache, clock, TimeSpan.FromMinutes(30), maxGenerationEntries: 50);
        var currentUser = new MutableCurrentUserService(TenantA);

        var docA1 = CreateDoctor(TenantA, "Khaled", "A1", MedicalSpecialty.Cardiology, "LIC-EA1");
        var docA2 = CreateDoctor(TenantA, "Khaled", "A2", MedicalSpecialty.Cardiology, "LIC-EA2");
        var docB1 = CreateDoctor(TenantB, "Maged", "B1", MedicalSpecialty.Cardiology, "LIC-EB1");

        var tenantADocs = new List<Doctor> { docA1 };
        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Doctors.GetBySpecialtyAsync(MedicalSpecialty.Cardiology))
            .ReturnsAsync(() => currentUser.TenantId == TenantA ? tenantADocs.ToList() : [docB1]);

        var handler = new GetDoctorsBySpecialtyQueryHandler(uow.Object, CreateDoctorMapperMock().Object, cache, currentUser);

        // Warm both tenants at t = 0
        (await handler.Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.Cardiology, 1, 10), CancellationToken.None))
            .Value!.Items.Should().ContainSingle(d => d.Id == docA1.Id);
        currentUser.TenantId = TenantB;
        (await handler.Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.Cardiology, 1, 10), CancellationToken.None))
            .Value!.Items.Should().ContainSingle(d => d.Id == docB1.Id);

        TenantScopedCacheKeys.TryDoctorsBySpecialtyGenerationKey(TenantA, out var genKeyA).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorsBySpecialtyGenerationKey(TenantB, out var genKeyB).Should().BeTrue();
        var genA1 = await cache.GetGenerationAsync(genKeyA);
        var genB1 = await cache.GetGenerationAsync(genKeyB);

        // At t = 20m: touch Tenant B (triggers sliding refresh -> Tenant B expires at t = 50m; Tenant A still expires at t = 30m)
        clock.Advance(TimeSpan.FromMinutes(20));
        (await handler.Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.Cardiology, 1, 10), CancellationToken.None))
            .Value!.Items.Should().ContainSingle(d => d.Id == docB1.Id);

        // At t = 35m: Tenant A's generation expired, Tenant B's is still live
        tenantADocs.Add(docA2);
        clock.Advance(TimeSpan.FromMinutes(15));

        currentUser.TenantId = TenantA;
        var aAfterExpiry = await handler.Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.Cardiology, 1, 10), CancellationToken.None);
        aAfterExpiry.Value!.Items.Should().HaveCount(2);
        aAfterExpiry.Value.Items.Should().NotContain(d => d.Id == docB1.Id);

        var genA2 = await cache.GetGenerationAsync(genKeyA);
        genA2.Should().NotBe(genA1);
        (await cache.GetGenerationAsync(genKeyB)).Should().Be(genB1);

        // Tenant B still hits its untouched cache (0 additional DB calls for Tenant B)
        currentUser.TenantId = TenantB;
        var bStillCached = await handler.Handle(new GetDoctorsBySpecialtyQuery(MedicalSpecialty.Cardiology, 1, 10), CancellationToken.None);
        bStillCached.Value!.Items.Should().ContainSingle(d => d.Id == docB1.Id);
        uow.Verify(u => u.Doctors.GetBySpecialtyAsync(MedicalSpecialty.Cardiology), Times.Exactly(3));
    }

    [Fact]
    public async Task MemoryCacheGenerations_DoctorAndDateScopesRemainIndependent_AcrossExpirationAndInvalidation()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache, clock, TimeSpan.FromMinutes(30), maxGenerationEntries: 50);
        var currentUser = new MutableCurrentUserService(TenantA);

        var day1 = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc); // Monday
        var day2 = new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc); // Tuesday

        var doc1 = CreateDoctorWithShift(TenantA, SharedDoctorId, day1.DayOfWeek, new TimeOnly(9, 0), new TimeOnly(10, 0), 30);
        doc1.AddWorkingShift(new WorkingShift(day2.DayOfWeek, new TimeOnly(10, 0), new TimeOnly(11, 0), 30));
        var doc2 = CreateDoctorWithShift(TenantA, OtherDoctorId, day1.DayOfWeek, new TimeOnly(11, 0), new TimeOnly(12, 0), 30);

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Doctors.GetByIdAsync(SharedDoctorId)).ReturnsAsync(doc1);
        uow.Setup(u => u.Doctors.GetByIdAsync(OtherDoctorId)).ReturnsAsync(doc2);
        uow.Setup(u => u.Appointments.GetDoctorScheduleAsync(It.IsAny<Guid>(), It.IsAny<DateTime>())).ReturnsAsync([]);

        var handler = new GetDoctorAvailabilityQueryHandler(uow.Object, CreateDoctorMapperMock().Object, cache, currentUser);

        // Warm (Doc1, Day1), (Doc1, Day2), and (Doc2, Day1)
        (await handler.Handle(new GetDoctorAvailabilityQuery(SharedDoctorId, day1), CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await handler.Handle(new GetDoctorAvailabilityQuery(SharedDoctorId, day2), CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await handler.Handle(new GetDoctorAvailabilityQuery(OtherDoctorId, day1), CancellationToken.None)).IsSuccess.Should().BeTrue();

        // Date-level invalidation on (Doc1, Day1) -> ONLY (Doc1, Day1) misses; (Doc1, Day2) and (Doc2, Day1) stay hits
        await cache.InvalidateDoctorAvailabilityAsync(TenantA, SharedDoctorId, day1);
        await handler.Handle(new GetDoctorAvailabilityQuery(SharedDoctorId, day1), CancellationToken.None);
        await handler.Handle(new GetDoctorAvailabilityQuery(SharedDoctorId, day2), CancellationToken.None);
        await handler.Handle(new GetDoctorAvailabilityQuery(OtherDoctorId, day1), CancellationToken.None);
        uow.Verify(u => u.Appointments.GetDoctorScheduleAsync(SharedDoctorId, day1), Times.Exactly(2));
        uow.Verify(u => u.Appointments.GetDoctorScheduleAsync(SharedDoctorId, day2), Times.Once);
        uow.Verify(u => u.Appointments.GetDoctorScheduleAsync(OtherDoctorId, day1), Times.Once);

        // Doctor-level invalidation on Doc1 -> BOTH (Doc1, Day1) and (Doc1, Day2) miss; (Doc2, Day1) stays a hit
        await cache.InvalidateDoctorAvailabilityForDoctorAsync(TenantA, SharedDoctorId);
        await handler.Handle(new GetDoctorAvailabilityQuery(SharedDoctorId, day1), CancellationToken.None);
        await handler.Handle(new GetDoctorAvailabilityQuery(SharedDoctorId, day2), CancellationToken.None);
        await handler.Handle(new GetDoctorAvailabilityQuery(OtherDoctorId, day1), CancellationToken.None);
        uow.Verify(u => u.Appointments.GetDoctorScheduleAsync(SharedDoctorId, day1), Times.Exactly(3));
        uow.Verify(u => u.Appointments.GetDoctorScheduleAsync(SharedDoctorId, day2), Times.Exactly(2));
        uow.Verify(u => u.Appointments.GetDoctorScheduleAsync(OtherDoctorId, day1), Times.Once);

        // At t = 20m: refresh Doc2 only; at t = 35m: Doc1's idle date/doc tokens expire while Doc2 remains cached
        clock.Advance(TimeSpan.FromMinutes(20));
        await handler.Handle(new GetDoctorAvailabilityQuery(OtherDoctorId, day1), CancellationToken.None);

        clock.Advance(TimeSpan.FromMinutes(15));
        await handler.Handle(new GetDoctorAvailabilityQuery(SharedDoctorId, day2), CancellationToken.None);
        await handler.Handle(new GetDoctorAvailabilityQuery(OtherDoctorId, day1), CancellationToken.None);
        uow.Verify(u => u.Appointments.GetDoctorScheduleAsync(SharedDoctorId, day2), Times.Exactly(3));
        uow.Verify(u => u.Appointments.GetDoctorScheduleAsync(OtherDoctorId, day1), Times.Once);
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 9. Unit 2.1 Final Review — DI Lifetime, Strict Concurrent Cap,
    //    Compare-and-Remove Protection & Opportunistic Sweeper Lifecycle
    // ══════════════════════════════════════════════════════════════════════════

    [Theory]
    [InlineData(null)]
    [InlineData("localhost:6379")]
    public async Task MemoryCacheService_DiRegistration_SharesSingleGenerationStoreAcrossRequestScopes(string? redisConnStr)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["ConnectionStrings:DefaultConnection"] = "Server=(localdb)\\mssqllocaldb;Database=MediQueueDiTest;Trusted_Connection=True;"
        };
        if (redisConnStr is not null)
        {
            values["ConnectionStrings:Redis"] = redisConnStr;
        }

        var config = new InMemoryTestConfiguration(values);
        var services = new ServiceCollection();
        services.AddApplicationServices();
        services.AddInfrastructureServices(config);

        // Verify exact DI lifetime registrations: both ICacheService and IMemoryCache must be Singleton
        var cacheDescriptors = services.Where(d => d.ServiceType == typeof(ICacheService)).ToList();
        cacheDescriptors.Should().ContainSingle();
        cacheDescriptors[0].Lifetime.Should().Be(ServiceLifetime.Singleton);
        cacheDescriptors[0].ImplementationType.Should().Be(typeof(MemoryCacheService));

        services.Where(d => d.ImplementationType == typeof(MemoryCacheService))
            .Should().OnlyContain(d => d.Lifetime == ServiceLifetime.Singleton);

        var memCacheDescriptor = services.LastOrDefault(d => d.ServiceType == typeof(IMemoryCache));
        memCacheDescriptor.Should().NotBeNull();
        memCacheDescriptor!.Lifetime.Should().Be(ServiceLifetime.Singleton);

        // Resolve across two independent HTTP-style DI scopes and prove shared generation state
        using var provider = services.BuildServiceProvider();
        using var scope1 = provider.CreateScope();
        using var scope2 = provider.CreateScope();

        var cache1 = scope1.ServiceProvider.GetRequiredService<ICacheService>();
        var cache2 = scope2.ServiceProvider.GetRequiredService<ICacheService>();

        cache1.Should().BeOfType<MemoryCacheService>();
        ReferenceEquals(cache1, cache2).Should().BeTrue();

        TenantScopedCacheKeys.TryPatientSearchGenerationKey(TenantA, out var genKey).Should().BeTrue();
        var genFromRequest1 = await cache1.GetGenerationAsync(genKey);
        var genFromRequest2 = await cache2.GetGenerationAsync(genKey);
        genFromRequest2.Should().Be(genFromRequest1);

        // Invalidation in request scope 2 is immediately visible in request scope 1
        var advancedInRequest2 = await cache2.AdvanceGenerationAsync(genKey);
        advancedInRequest2.Should().NotBe(genFromRequest1);
        (await cache1.GetGenerationAsync(genKey)).Should().Be(advancedInRequest2);
        ((MemoryCacheService)cache1).TrackedGenerationCount.Should().Be(1);
    }

    [Fact]
    public async Task MemoryCacheGenerations_ConcurrentAdditionsAboveCap_StrictlyEnforceCapWithZeroOvershoot()
    {
        const int maxEntries = 10;
        const int workerCount = 16;
        const int keysPerWorker = 20;

        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache, clock, TimeSpan.FromMinutes(30), maxEntries);

        using var startBarrier = new Barrier(workerCount + 1);
        var returnedTokens = new ConcurrentBag<string>();
        int maxObservedCount = 0;
        int completedWorkers = 0;

        void RecordCount(int current)
        {
            while (true)
            {
                var snapshot = Volatile.Read(ref maxObservedCount);
                if (current <= snapshot)
                    return;
                if (Interlocked.CompareExchange(ref maxObservedCount, current, snapshot) == snapshot)
                    return;
            }
        }

        // Dedicated OS threads (TaskCreationOptions.LongRunning) avoid ThreadPool starvation
        // on synchronous Barrier.SignalAndWait across low-core CI runners while maximizing true parallelism.
        var observerTask = Task.Factory.StartNew(() =>
        {
            startBarrier.SignalAndWait();
            while (Volatile.Read(ref completedWorkers) < workerCount)
            {
                RecordCount(cache.TrackedGenerationCount);
            }
            RecordCount(cache.TrackedGenerationCount);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var workerTasks = Enumerable.Range(0, workerCount).Select(workerId => Task.Factory.StartNew(async () =>
        {
            startBarrier.SignalAndWait();
            try
            {
                for (int i = 0; i < keysPerWorker; i++)
                {
                    var key = $"mq:t:1:gen:avail:d:{workerId}:k:{i}";
                    var token = (i % 2 == 0)
                        ? await cache.GetGenerationAsync(key)
                        : await cache.AdvanceGenerationAsync(key);
                    returnedTokens.Add(token);
                    RecordCount(cache.TrackedGenerationCount);
                }
            }
            finally
            {
                Interlocked.Increment(ref completedWorkers);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()).ToArray();

        await Task.WhenAll(workerTasks);
        await observerTask;

        // Strict hard-cap invariant: zero overshoot even mid-burst across 16 concurrent threads
        Volatile.Read(ref maxObservedCount).Should().BeLessOrEqualTo(maxEntries);
        cache.TrackedGenerationCount.Should().BeLessOrEqualTo(maxEntries);
        returnedTokens.Should().HaveCount(workerCount * keysPerWorker);
        returnedTokens.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task MemoryCacheGenerations_CleanupCompareAndRemove_ProtectsConcurrentlyAdvancedOrRefreshedEntries()
    {
        // ── Subtest A: Capacity eviction vs concurrent AdvanceGenerationAsync ──
        {
            var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
            using var memoryCache = new MemoryCache(new MemoryCacheOptions());
            var cache = new InterceptableMemoryCacheService(memoryCache, clock, TimeSpan.FromMinutes(30), maxGenerationEntries: 2);

            var initialA = await cache.GetGenerationAsync("mq:gen:keyA"); // exp = +30m, seq = 1 (oldest)
            clock.Advance(TimeSpan.FromMinutes(2));
            var initialB = await cache.GetGenerationAsync("mq:gen:keyB"); // exp = +32m, seq = 2
            clock.Advance(TimeSpan.FromMinutes(1)); // t = 3m; advancing keyA yields exp = +33m > +32m

            var evictorPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var advanceCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            cache.ArmOnce("mq:gen:keyA", () =>
            {
                evictorPaused.TrySetResult();
                advanceCompleted.Task.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            });

            var insertKeyCTask = Task.Run(() => cache.GetGenerationAsync("mq:gen:keyC"));
            await evictorPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Concurrently advance keyA while evictor holds stale snapshot of keyA
            var advancedA = await cache.AdvanceGenerationAsync("mq:gen:keyA");
            advancedA.Should().NotBe(initialA);
            advanceCompleted.TrySetResult();

            await insertKeyCTask;

            // Compare-and-remove rejected stale removal of keyA; keyB was evicted instead
            (await cache.GetGenerationAsync("mq:gen:keyA")).Should().Be(advancedA);
            cache.TrackedGenerationCount.Should().Be(2);
            (await cache.GetGenerationAsync("mq:gen:keyB")).Should().NotBe(initialB);
        }

        // ── Subtest B: Capacity eviction vs concurrent sliding TTL refresh ──
        {
            var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
            using var memoryCache = new MemoryCache(new MemoryCacheOptions());
            var cache = new InterceptableMemoryCacheService(memoryCache, clock, TimeSpan.FromMinutes(30), maxGenerationEntries: 2);

            var initialA = await cache.GetGenerationAsync("mq:gen:keyA"); // exp = +30m
            clock.Advance(TimeSpan.FromMinutes(2));
            var initialB = await cache.GetGenerationAsync("mq:gen:keyB"); // exp = +32m
            clock.Advance(TimeSpan.FromMinutes(18)); // t = 20m; keyA is within refresh window (30m <= 20m + 15m)

            var evictorPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var refreshCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            cache.ArmOnce("mq:gen:keyA", () =>
            {
                evictorPaused.TrySetResult();
                refreshCompleted.Task.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            });

            var insertKeyCTask = Task.Run(() => cache.GetGenerationAsync("mq:gen:keyC"));
            await evictorPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Concurrently refresh keyA sliding TTL from +30m -> +50m while keeping initialA token
            var refreshedA = await cache.GetGenerationAsync("mq:gen:keyA");
            refreshedA.Should().Be(initialA);
            refreshCompleted.TrySetResult();

            await insertKeyCTask;

            // Compare-and-remove rejected stale removal of keyA; keyB (+32m) was evicted instead
            (await cache.GetGenerationAsync("mq:gen:keyA")).Should().Be(initialA);
            cache.TrackedGenerationCount.Should().Be(2);
            (await cache.GetGenerationAsync("mq:gen:keyB")).Should().NotBe(initialB);
        }

        // ── Subtest C: Opportunistic expired sweep vs concurrent AdvanceGenerationAsync ──
        {
            var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
            using var memoryCache = new MemoryCache(new MemoryCacheOptions());
            var cache = new InterceptableMemoryCacheService(memoryCache, clock, TimeSpan.FromMinutes(30), maxGenerationEntries: 10);

            var initialA = await cache.GetGenerationAsync("mq:gen:keyA"); // exp = +30m
            clock.Advance(TimeSpan.FromMinutes(20));
            await cache.GetGenerationAsync("mq:gen:trigger"); // exp = +50m; runs sweep -> nextSweep = +21m
            clock.Advance(TimeSpan.FromMinutes(11)); // t = 31m -> keyA expired, sweep due

            var sweeperPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var advanceCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            cache.ArmOnce("mq:gen:keyA", () =>
            {
                sweeperPaused.TrySetResult();
                advanceCompleted.Task.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            });

            var sweepTriggerTask = Task.Run(() => cache.GetGenerationAsync("mq:gen:trigger"));
            await sweeperPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Concurrently advance keyA before sweeper calls TryRemove(expiredKvp)
            var advancedA = await cache.AdvanceGenerationAsync("mq:gen:keyA");
            advancedA.Should().NotBe(initialA);
            advanceCompleted.TrySetResult();

            await sweepTriggerTask;

            // Sweeper must not wipe keyA's concurrently advanced generation
            (await cache.GetGenerationAsync("mq:gen:keyA")).Should().Be(advancedA);
            cache.TrackedGenerationCount.Should().Be(2);
        }
    }

    [Fact]
    public async Task MemoryCacheGenerations_IdleCleanup_IsOpportunisticAndReclaimsOnNextOperation()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache, clock, TimeSpan.FromMinutes(30), maxGenerationEntries: 100);

        // No background timer / disposable resource exists on MemoryCacheService
        cache.Should().NotBeAssignableTo<IDisposable>();
        cache.Should().NotBeAssignableTo<IAsyncDisposable>();

        for (int i = 0; i < 12; i++)
        {
            await cache.GetGenerationAsync($"mq:gen:idle:{i}");
        }
        cache.TrackedGenerationCount.Should().Be(12);

        // Advance well past 30-minute TTL and 1-minute sweep interval WITHOUT any incoming call:
        // Opportunistic sweeper does NOT run while application is idle.
        clock.Advance(TimeSpan.FromMinutes(31));
        cache.TrackedGenerationCount.Should().Be(12);

        // First incoming operation triggers opportunistic sweep and reclaims all 12 expired entries
        await cache.GetGenerationAsync("mq:gen:live");
        cache.TrackedGenerationCount.Should().Be(1);

        // Verify 1-minute sweep throttle AND immediate direct-read rotation of expired entries
        var tokenA1 = await cache.GetGenerationAsync("mq:gen:keyA"); // exp = t + 30m (61m)
        await cache.GetGenerationAsync("mq:gen:keyB");               // exp = t + 30m (61m)

        // At t = 60m 40s: touch keyLive -> runs sweep (nothing expired), next sweep gated until 61m 40s
        clock.Advance(TimeSpan.FromMinutes(29) + TimeSpan.FromSeconds(40));
        await cache.GetGenerationAsync("mq:gen:live");
        cache.TrackedGenerationCount.Should().Be(3);

        // At t = 61m 10s: keyA & keyB are expired, but 1-minute sweep interval has not elapsed yet
        clock.Advance(TimeSpan.FromSeconds(30));
        await cache.GetGenerationAsync("mq:gen:live");
        cache.TrackedGenerationCount.Should().Be(3); // Sweep throttled until 61m 40s

        // Direct read on expired keyA STILL rotates immediately without waiting for sweep
        var tokenA2 = await cache.GetGenerationAsync("mq:gen:keyA");
        tokenA2.Should().NotBe(tokenA1);

        // At t = 61m 40s: sweep interval elapses -> next call reclaims idle expired keyB
        clock.Advance(TimeSpan.FromSeconds(30));
        await cache.GetGenerationAsync("mq:gen:live");
        cache.TrackedGenerationCount.Should().Be(2); // keyA (fresh) + live remain; keyB reclaimed
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 10. Phase G2 — Units 3–6 (Redis Hardening, VisitFinalized Persistence,
    //     DeactivatePatient Cascade Invalidation & Post-Commit Resilience)
    // ══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task RedisCacheService_RemoveByPrefix_SkipsDisconnectedServers_BatchesDeletes_AndContinuesPastFailedEndpoint()
    {
        var dbMock = new Mock<IDatabase>();
        dbMock.SetupGet(d => d.Database).Returns(0);

        var deletedBatchSizes = new List<int>();
        dbMock.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey[]>(), It.IsAny<CommandFlags>()))
            .Callback<RedisKey[], CommandFlags>((keys, _) => deletedBatchSizes.Add(keys.Length))
            .ReturnsAsync((RedisKey[] keys, CommandFlags _) => keys.Length);

        var disconnectedEp = new DnsEndPoint("redis-down", 6379);
        var failingEp = new DnsEndPoint("redis-failing", 6379);
        var healthyEp = new DnsEndPoint("redis-healthy", 6379);

        var disconnectedServer = new Mock<IServer>();
        disconnectedServer.SetupGet(s => s.IsConnected).Returns(false);
        disconnectedServer.SetupGet(s => s.IsReplica).Returns(false);

        var failingServer = new Mock<IServer>();
        failingServer.SetupGet(s => s.IsConnected).Returns(true);
        failingServer.SetupGet(s => s.IsReplica).Returns(false);
        failingServer.SetupGet(s => s.ServerType).Returns(ServerType.Standalone);
        failingServer.Setup(s => s.Keys(0, It.IsAny<RedisValue>(), It.IsAny<int>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CommandFlags>()))
            .Throws(new RedisConnectionException(ConnectionFailureType.SocketFailure, "Transient node drop"));

        var healthyKeys = Enumerable.Range(0, 235).Select(i => new RedisKey($"mq:t:a:key:{i}")).ToArray();
        var healthyServer = new Mock<IServer>();
        healthyServer.SetupGet(s => s.IsConnected).Returns(true);
        healthyServer.SetupGet(s => s.IsReplica).Returns(false);
        healthyServer.SetupGet(s => s.ServerType).Returns(ServerType.Standalone);
        healthyServer.Setup(s => s.Keys(0, It.IsAny<RedisValue>(), It.IsAny<int>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CommandFlags>()))
            .Returns(healthyKeys);

        var muxMock = new Mock<IConnectionMultiplexer>();
        muxMock.Setup(m => m.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(dbMock.Object);
        muxMock.Setup(m => m.GetEndPoints(It.IsAny<bool>())).Returns([disconnectedEp, failingEp, healthyEp]);
        muxMock.Setup(m => m.GetServer(disconnectedEp, It.IsAny<object>())).Returns(disconnectedServer.Object);
        muxMock.Setup(m => m.GetServer(failingEp, It.IsAny<object>())).Returns(failingServer.Object);
        muxMock.Setup(m => m.GetServer(healthyEp, It.IsAny<object>())).Returns(healthyServer.Object);

        var logger = new RecordingLogger<RedisCacheService>();
        var service = new RedisCacheService(muxMock.Object, logger);

        // Whitespace prefix must never scan
        await service.RemoveByPrefixAsync("   ");
        muxMock.Verify(m => m.GetEndPoints(It.IsAny<bool>()), Times.Never);

        // Connected healthy primary is drained in bounded batches (100, 100, 35) despite failing & disconnected siblings
        await service.RemoveByPrefixAsync("mq:t:a:");

        disconnectedServer.Verify(s => s.Keys(It.IsAny<int>(), It.IsAny<RedisValue>(), It.IsAny<int>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CommandFlags>()), Times.Never);
        deletedBatchSizes.Should().Equal([100, 100, 35]);
        logger.Warnings.Should().ContainSingle(w => w.Contains("redis-failing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RedisCacheService_RemoveByPrefix_ClusterTopologyAndCrossSlotFallback_DeletePerKeySafely()
    {
        // ── Subcase A: Cluster server deletes per-key (never multi-key DEL) ──
        {
            var dbMock = new Mock<IDatabase>();
            dbMock.SetupGet(d => d.Database).Returns(0);
            var singleDeletes = new ConcurrentBag<string>();
            dbMock.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
                .Callback<RedisKey, CommandFlags>((k, _) => singleDeletes.Add(k.ToString()))
                .ReturnsAsync(true);

            var clusterEp = new DnsEndPoint("redis-cluster-1", 6379);
            var clusterServer = new Mock<IServer>();
            clusterServer.SetupGet(s => s.IsConnected).Returns(true);
            clusterServer.SetupGet(s => s.IsReplica).Returns(false);
            clusterServer.SetupGet(s => s.ServerType).Returns(ServerType.Cluster);
            clusterServer.Setup(s => s.Keys(0, It.IsAny<RedisValue>(), It.IsAny<int>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CommandFlags>()))
                .Returns([new RedisKey("mq:t:a:1"), new RedisKey("mq:t:a:2"), new RedisKey("mq:t:a:3")]);

            var muxMock = new Mock<IConnectionMultiplexer>();
            muxMock.Setup(m => m.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(dbMock.Object);
            muxMock.Setup(m => m.GetEndPoints(It.IsAny<bool>())).Returns([clusterEp]);
            muxMock.Setup(m => m.GetServer(clusterEp, It.IsAny<object>())).Returns(clusterServer.Object);

            var service = new RedisCacheService(muxMock.Object);
            await service.RemoveByPrefixAsync("mq:t:a:");

            dbMock.Verify(d => d.KeyDeleteAsync(It.IsAny<RedisKey[]>(), It.IsAny<CommandFlags>()), Times.Never);
            singleDeletes.Should().BeEquivalentTo(["mq:t:a:1", "mq:t:a:2", "mq:t:a:3"]);
        }

        // ── Subcase B: Standalone/proxied server hitting CROSSSLOT falls back to per-key DEL ──
        {
            var dbMock = new Mock<IDatabase>();
            dbMock.SetupGet(d => d.Database).Returns(0);
            dbMock.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey[]>(), It.IsAny<CommandFlags>()))
                .ThrowsAsync(new RedisServerException("CROSSSLOT Keys in request don't hash to the same slot"));

            var fallbackDeletes = new ConcurrentBag<string>();
            dbMock.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
                .Callback<RedisKey, CommandFlags>((k, _) => fallbackDeletes.Add(k.ToString()))
                .ReturnsAsync(true);

            var proxyEp = new DnsEndPoint("redis-proxy", 6379);
            var proxyServer = new Mock<IServer>();
            proxyServer.SetupGet(s => s.IsConnected).Returns(true);
            proxyServer.SetupGet(s => s.IsReplica).Returns(false);
            proxyServer.SetupGet(s => s.ServerType).Returns(ServerType.Standalone);
            proxyServer.Setup(s => s.Keys(0, It.IsAny<RedisValue>(), It.IsAny<int>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CommandFlags>()))
                .Returns([new RedisKey("mq:t:a:x"), new RedisKey("mq:t:a:y")]);

            var muxMock = new Mock<IConnectionMultiplexer>();
            muxMock.Setup(m => m.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(dbMock.Object);
            muxMock.Setup(m => m.GetEndPoints(It.IsAny<bool>())).Returns([proxyEp]);
            muxMock.Setup(m => m.GetServer(proxyEp, It.IsAny<object>())).Returns(proxyServer.Object);

            var logger = new RecordingLogger<RedisCacheService>();
            var service = new RedisCacheService(muxMock.Object, logger);
            await service.RemoveByPrefixAsync("mq:t:a:");

            fallbackDeletes.Should().BeEquivalentTo(["mq:t:a:x", "mq:t:a:y"]);
            logger.Warnings.Should().ContainSingle(w => w.Contains("CROSSSLOT", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task RedisCacheService_ReadWriteRemove_HandlesCorruptPayloadAndTransientRedisErrorsGracefully()
    {
        // ── Corrupt JSON payload -> returns default, logs warning, and evicts corrupt key ──
        var store = new ConcurrentDictionary<string, RedisValue>(StringComparer.Ordinal)
        {
            ["mq:corrupt"] = "{not-valid-json"
        };
        var dbMock = new Mock<IDatabase>();
        dbMock.SetupGet(d => d.Database).Returns(0);
        dbMock.Setup(d => d.StringGetAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey k, CommandFlags _) => store.TryGetValue(k.ToString(), out var v) ? v : RedisValue.Null);
        dbMock.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey k, CommandFlags flags) => store.TryRemove(k.ToString(), out _));

        var muxMock = new Mock<IConnectionMultiplexer>();
        muxMock.Setup(m => m.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(dbMock.Object);

        var logger = new RecordingLogger<RedisCacheService>();
        var service = new RedisCacheService(muxMock.Object, logger);

        var corruptResult = await service.GetAsync<PagedResult<PatientSummaryDto>>("mq:corrupt");
        corruptResult.Should().BeNull();
        store.ContainsKey("mq:corrupt").Should().BeFalse();
        logger.Warnings.Should().ContainSingle(w => w.Contains("mq:corrupt", StringComparison.Ordinal));

        // ── Transient Redis errors on GetAsync / SetAsync / RemoveAsync degrade without throwing ──
        var failingDb = new Mock<IDatabase>();
        failingDb.Setup(d => d.StringGetAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Redis down"));
        failingDb.Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Redis down"));
        failingDb.Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Redis down"));
        failingDb.Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<When>()))
            .ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Redis down"));
        failingDb.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ThrowsAsync(new TimeoutException("Redis timeout"));

        var failingMux = new Mock<IConnectionMultiplexer>();
        failingMux.Setup(m => m.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(failingDb.Object);

        var failLogger = new RecordingLogger<RedisCacheService>();
        var failingService = new RedisCacheService(failingMux.Object, failLogger);

        (await failingService.GetAsync<string>("mq:k1")).Should().BeNull();
        await failingService.SetAsync("mq:k1", "value", TimeSpan.FromMinutes(1));
        await failingService.RemoveAsync("mq:k1");
        failLogger.Warnings.Should().HaveCount(3);
    }

    [Fact]
    public async Task VisitFinalizedEventHandler_PersistsAppointmentCompletion_AndInvalidatesStrictlyAfterSave_WithOrWithoutProcedures()
    {
        var currentUser = new MutableCurrentUserService(TenantA);
        var todayUtc = DateTime.UtcNow.Date;

        // ── Subcase A: Zero procedures -> SaveChangesAsync MUST still be called BEFORE cache invalidation ──
        {
            var events = new List<string>();
            var appt = CreateAppointment(TenantA, SharedDoctorId, todayUtc.AddHours(9), "Consultation");
            appt.Confirm();
            appt.CheckIn();
            appt.Start();
            var visit = ClinicalVisit.Create(appt.Id, SharedDoctorId, appt.PatientId, DateTime.UtcNow);
            visit.TenantId = TenantA;

            var uow = new Mock<IUnitOfWork>();
            uow.Setup(u => u.ClinicalVisits.GetByIdAsync(visit.Id)).ReturnsAsync(visit);
            uow.Setup(u => u.Appointments.GetByIdAsync(appt.Id)).ReturnsAsync(appt);
            uow.Setup(u => u.Appointments.UpdateAsync(appt))
                .Callback(() => events.Add("UpdateAppointment"))
                .Returns(Task.CompletedTask);
            uow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
                .Callback(() => events.Add("SaveChanges"))
                .ReturnsAsync(1);
            uow.Setup(u => u.Patients.GetByIdAsync(visit.PatientId)).ReturnsAsync((Patient?)null);

            var cacheMock = new Mock<ICacheService>();
            cacheMock.Setup(c => c.AdvanceGenerationAsync(It.IsAny<string>()))
                .Callback(() => events.Add("InvalidateCache"))
                .ReturnsAsync("gen-2");

            var handler = new VisitFinalizedEventHandler(Mock.Of<IEmailService>(), uow.Object, cacheMock.Object, currentUser);
            await handler.Handle(
                new DomainEventNotification<VisitFinalizedEvent>(new VisitFinalizedEvent(visit.Id, appt.PatientId, SharedDoctorId, DateTime.UtcNow)),
                CancellationToken.None);

            appt.Status.Should().Be(AppointmentStatus.Completed);
            events.Should().Equal(["UpdateAppointment", "SaveChanges", "InvalidateCache"]);
            uow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
        }

        // ── Subcase B: With procedures -> appointment + invoice saved together in ONE SaveChanges BEFORE invalidation ──
        {
            var events = new List<string>();
            var appt = CreateAppointment(TenantA, SharedDoctorId, todayUtc.AddHours(10), "Procedure");
            appt.Confirm();
            appt.CheckIn();
            appt.Start();
            var visit = ClinicalVisit.Create(appt.Id, SharedDoctorId, appt.PatientId, DateTime.UtcNow);
            visit.TenantId = TenantA;
            visit.AddProcedure(new MedicalCode(MedicalCodeSystem.CPT, "99213", "Office Visit"), "Office Visit", new Money(150m));

            var uow = new Mock<IUnitOfWork>();
            uow.Setup(u => u.ClinicalVisits.GetByIdAsync(visit.Id)).ReturnsAsync(visit);
            uow.Setup(u => u.Appointments.GetByIdAsync(appt.Id)).ReturnsAsync(appt);
            uow.Setup(u => u.Appointments.UpdateAsync(appt))
                .Callback(() => events.Add("UpdateAppointment"))
                .Returns(Task.CompletedTask);
            uow.Setup(u => u.Invoices.AddAsync(It.IsAny<Invoice>()))
                .Callback(() => events.Add("AddInvoice"))
                .Returns(Task.CompletedTask);
            uow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
                .Callback(() => events.Add("SaveChanges"))
                .ReturnsAsync(2);
            uow.Setup(u => u.Patients.GetByIdAsync(visit.PatientId)).ReturnsAsync((Patient?)null);

            var cacheMock = new Mock<ICacheService>();
            cacheMock.Setup(c => c.AdvanceGenerationAsync(It.IsAny<string>()))
                .Callback(() => events.Add("InvalidateCache"))
                .ReturnsAsync("gen-2");

            var handler = new VisitFinalizedEventHandler(Mock.Of<IEmailService>(), uow.Object, cacheMock.Object, currentUser);
            await handler.Handle(
                new DomainEventNotification<VisitFinalizedEvent>(new VisitFinalizedEvent(visit.Id, appt.PatientId, SharedDoctorId, DateTime.UtcNow)),
                CancellationToken.None);

            appt.Status.Should().Be(AppointmentStatus.Completed);
            events.Should().Equal(["UpdateAppointment", "AddInvoice", "SaveChanges", "InvalidateCache"]);
            uow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
        }

        // ── Subcase C: Already-Completed appointment -> idempotent (does not throw) ──
        {
            var appt = CreateAppointment(TenantA, SharedDoctorId, todayUtc.AddHours(11), "AlreadyDone");
            appt.Confirm();
            appt.CheckIn();
            appt.Start();
            appt.Complete();
            var visit = ClinicalVisit.Create(appt.Id, SharedDoctorId, appt.PatientId, DateTime.UtcNow);
            visit.TenantId = TenantA;

            var uow = new Mock<IUnitOfWork>();
            uow.Setup(u => u.ClinicalVisits.GetByIdAsync(visit.Id)).ReturnsAsync(visit);
            uow.Setup(u => u.Appointments.GetByIdAsync(appt.Id)).ReturnsAsync(appt);
            uow.Setup(u => u.Patients.GetByIdAsync(visit.PatientId)).ReturnsAsync((Patient?)null);

            var cacheMock = new Mock<ICacheService>(MockBehavior.Strict);

            var handler = new VisitFinalizedEventHandler(Mock.Of<IEmailService>(), uow.Object, cacheMock.Object, currentUser);
            await handler.Handle(
                new DomainEventNotification<VisitFinalizedEvent>(new VisitFinalizedEvent(visit.Id, appt.PatientId, SharedDoctorId, DateTime.UtcNow)),
                CancellationToken.None);

            uow.Verify(u => u.Appointments.UpdateAsync(It.IsAny<Appointment>()), Times.Never);
            uow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Fact]
    public async Task DeactivatePatientCommand_InvalidatesPatientSearchTodaysAppointmentsAndAffectedDoctorSlots_StrictlyAfterSave()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryCacheService(memoryCache);
        var currentUser = new MutableCurrentUserService(TenantA);

        var todayUtc = DateTime.UtcNow.Date;
        var day1 = todayUtc.AddDays(1);
        var day2 = todayUtc.AddDays(2);
        var day3Cancelled = todayUtc.AddDays(3);

        var patientA = CreatePatient(TenantA, "Nadia", "Kamel", "29001011234599");
        var apptDoc1Day1 = CreateAppointment(TenantA, SharedDoctorId, day1.AddHours(9), "Checkup");
        var apptDoc2Day2 = CreateAppointment(TenantA, OtherDoctorId, day2.AddHours(10), "Followup");
        apptDoc2Day2.Confirm();
        var apptCancelledDay3 = CreateAppointment(TenantA, SharedDoctorId, day3Cancelled.AddHours(11), "Cancelled");
        apptCancelledDay3.Cancel("Patient cancelled earlier");

        // Warm Tenant A and Tenant B caches across patient search, today's appointments, and all 3 doctor/date slots
        await cache.SetAsync(await GetActivePatientsKeyAsync(cache, TenantA, "nadia", 1, 20), PagedResult<PatientSummaryDto>.Create([], 0, 1, 20), TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActivePatientsKeyAsync(cache, TenantB, "nadia", 1, 20), PagedResult<PatientSummaryDto>.Create([], 0, 1, 20), TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveTodaysKeyAsync(cache, TenantA, todayUtc, null), new List<AppointmentListItemDto>(), TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveTodaysKeyAsync(cache, TenantB, todayUtc, null), new List<AppointmentListItemDto>(), TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, day1), new DoctorAvailabilityDto(), TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantA, OtherDoctorId, day2), new DoctorAvailabilityDto(), TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, day3Cancelled), new DoctorAvailabilityDto(), TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, day1), new DoctorAvailabilityDto(), TimeSpan.FromMinutes(5));
        await cache.SetAsync(await GetActiveAvailabilityKeyAsync(cache, TenantB, OtherDoctorId, day2), new DoctorAvailabilityDto(), TimeSpan.FromMinutes(5));

        var callOrder = new List<string>();
        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Patients.GetByIdAsync(patientA.Id)).ReturnsAsync(patientA);
        uow.Setup(u => u.Patients.UpdateAsync(patientA)).Returns(Task.CompletedTask);
        uow.Setup(u => u.Patients.SoftDeleteAsync(patientA.Id)).Returns(Task.CompletedTask);
        uow.Setup(u => u.Appointments.GetPatientHistoryAsync(patientA.Id, 1, 200))
            .Callback(() => callOrder.Add("LoadPatientAppointments"))
            .ReturnsAsync(new MediQueue.Domain.Common.PagedResult<Appointment>(
                [apptDoc1Day1, apptDoc2Day2, apptCancelledDay3], 3, 1, 200));
        uow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("SaveChanges"))
            .ReturnsAsync(1);

        var handler = new DeactivatePatientCommandHandler(uow.Object, cache, currentUser);
        var result = await handler.Handle(new DeactivatePatientCommand(patientA.Id, "Patient transferred"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        callOrder.Should().Equal(["LoadPatientAppointments", "SaveChanges"]);

        // Tenant A affected caches are all invalidated
        (await cache.GetAsync<PagedResult<PatientSummaryDto>>(await GetActivePatientsKeyAsync(cache, TenantA, "nadia", 1, 20))).Should().BeNull();
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantA, todayUtc, null))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, day1))).Should().BeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, OtherDoctorId, day2))).Should().BeNull();

        // Already-cancelled slot in Tenant A and ALL Tenant B caches remain preserved
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantA, SharedDoctorId, day3Cancelled))).Should().NotBeNull();
        (await cache.GetAsync<PagedResult<PatientSummaryDto>>(await GetActivePatientsKeyAsync(cache, TenantB, "nadia", 1, 20))).Should().NotBeNull();
        (await cache.GetAsync<List<AppointmentListItemDto>>(await GetActiveTodaysKeyAsync(cache, TenantB, todayUtc, null))).Should().NotBeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantB, SharedDoctorId, day1))).Should().NotBeNull();
        (await cache.GetAsync<DoctorAvailabilityDto>(await GetActiveAvailabilityKeyAsync(cache, TenantB, OtherDoctorId, day2))).Should().NotBeNull();
    }

    [Fact]
    public async Task PostCommitCacheInvalidation_WhenCacheFailsAfterDbCommit_ReturnsSuccessLogsWarningAndAttemptsRemainingKeys()
    {
        var currentUser = new MutableCurrentUserService(TenantA);
        var logger = new RecordingLogger();

        // ── 1. Multi-key invalidation continues to ALL remaining keys when key #1 throws ──
        var attemptedGenKeys = new List<string>();
        var failingCache = new Mock<ICacheService>();
        failingCache.Setup(c => c.AdvanceGenerationAsync(It.IsAny<string>()))
            .Callback<string>(k => attemptedGenKeys.Add(k))
            .ThrowsAsync(new TimeoutException("Redis down after commit"));

        var oldDay = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        var newDay = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);

        await failingCache.Object.InvalidateRescheduledAppointmentCachesAsync(TenantA, SharedDoctorId, oldDay, newDay, logger);

        attemptedGenKeys.Should().HaveCount(3);
        logger.Warnings.Should().HaveCount(3);

        // ── 2. Command handlers (DeactivatePatient & BookAppointment) still succeed after DB commit ──
        var patient = CreatePatient(TenantA, "Youssef", "Resilient", "29001011234598");
        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.Patients.GetByIdAsync(patient.Id)).ReturnsAsync(patient);
        uow.Setup(u => u.Patients.UpdateAsync(patient)).Returns(Task.CompletedTask);
        uow.Setup(u => u.Patients.SoftDeleteAsync(patient.Id)).Returns(Task.CompletedTask);
        uow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var deactivateRes = await new DeactivatePatientCommandHandler(uow.Object, failingCache.Object, currentUser)
            .Handle(new DeactivatePatientCommand(patient.Id, "Left clinic"), CancellationToken.None);
        deactivateRes.IsSuccess.Should().BeTrue();

        var activePatient = CreatePatient(TenantA, "Omar", "Active", "29001011234597");
        var futureSlot = DateTime.UtcNow.Date.AddDays(2).AddHours(10);
        var doc = CreateDoctorWithShift(TenantA, SharedDoctorId, futureSlot.DayOfWeek, new TimeOnly(9, 0), new TimeOnly(17, 0), 30);
        uow.Setup(u => u.Patients.GetByIdAsync(activePatient.Id)).ReturnsAsync(activePatient);
        uow.Setup(u => u.Doctors.GetByIdAsync(SharedDoctorId)).ReturnsAsync(doc);
        uow.Setup(u => u.Appointments.HasConflictAsync(SharedDoctorId, It.IsAny<DateTime>(), 30)).ReturnsAsync(false);
        uow.Setup(u => u.Appointments.AddAsync(It.IsAny<Appointment>())).Returns(Task.CompletedTask);

        var apptMapper = new Mock<IMapper>();
        apptMapper.Setup(m => m.Map<AppointmentDto>(It.IsAny<Appointment>())).Returns(new AppointmentDto());

        var bookHandler = new BookAppointmentCommandHandler(uow.Object, apptMapper.Object, failingCache.Object, currentUser);
        var bookRes = await bookHandler.Handle(new BookAppointmentCommand
        {
            PatientId = activePatient.Id,
            DoctorId = SharedDoctorId,
            ClinicId = TenantA,
            ScheduledAt = futureSlot,
            DurationMinutes = 30,
            Priority = AppointmentPriority.Routine,
            VisitType = VisitType.InPerson,
            ChiefComplaint = "Checkup"
        }, CancellationToken.None);
        bookRes.IsSuccess.Should().BeTrue();

        // ── 3. TenantCacheKeys.InvalidateAsync attempts BOTH snapshot and access keys on failure ──
        var removedTenantKeys = new List<string>();
        var failingRemoveCache = new Mock<ICacheService>();
        failingRemoveCache.Setup(c => c.RemoveAsync(It.IsAny<string>()))
            .Callback<string>(k => removedTenantKeys.Add(k))
            .ThrowsAsync(new TimeoutException("Redis remove failed"));

        var tenantLogger = new RecordingLogger();
        await failingRemoveCache.Object.InvalidateAsync(TenantA, "clinic-alpha", tenantLogger);
        removedTenantKeys.Should().Equal([TenantCacheKeys.Snapshot("clinic-alpha"), TenantCacheKeys.Access(TenantA)]);
        tenantLogger.Warnings.Should().HaveCount(2);

        // ── 4. SetIfGenerationMatchesAsync absorbs transient SetAsync failure after DB read ──
        var setFailCache = new Mock<ICacheService>();
        setFailCache.Setup(c => c.GetGenerationAsync(It.IsAny<string>())).ReturnsAsync("gen-1");
        setFailCache.Setup(c => c.SetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>()))
            .ThrowsAsync(new TimeoutException("Redis write failed"));

        var setLogger = new RecordingLogger();
        await setFailCache.Object.SetIfGenerationMatchesAsync("mq:gen:k", "gen-1", "mq:data:k", "payload", TimeSpan.FromMinutes(1), setLogger);
        setLogger.Warnings.Should().ContainSingle();

        // ── 5. OperationCanceledException is NEVER swallowed ──
        var cancelledCache = new Mock<ICacheService>();
        cancelledCache.Setup(c => c.AdvanceGenerationAsync(It.IsAny<string>()))
            .ThrowsAsync(new OperationCanceledException());

        var cancelAct = () => cancelledCache.Object.InvalidatePatientSearchAsync(TenantA, logger);
        await cancelAct.Should().ThrowAsync<OperationCanceledException>();
    }

    // ══════════════════════════════════════════════════════════════════════════
    // Helpers
    // ══════════════════════════════════════════════════════════════════════════

    private class RecordingLogger : ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private sealed class RecordingLogger<T> : RecordingLogger, ILogger<T>
    {
    }

    private sealed class InterceptableMemoryCacheService : MemoryCacheService
    {
        private string? _targetKey;
        private Action? _callback;

        public InterceptableMemoryCacheService(
            IMemoryCache cache,
            TimeProvider timeProvider,
            TimeSpan generationTtl,
            int maxGenerationEntries)
            : base(cache, timeProvider, generationTtl, maxGenerationEntries)
        {
        }

        public void ArmOnce(string targetKey, Action callback)
        {
            _targetKey = targetKey;
            Volatile.Write(ref _callback, callback);
        }

        protected override void OnBeforeGenerationRemoval(string generationKey)
        {
            if (string.Equals(generationKey, _targetKey, StringComparison.Ordinal))
            {
                var callback = Interlocked.Exchange(ref _callback, null);
                callback?.Invoke();
            }
        }
    }

    private sealed class InMemoryTestConfiguration : IConfiguration
    {
        private readonly Dictionary<string, string?> _values;

        public InMemoryTestConfiguration(Dictionary<string, string?> values)
            => _values = new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase);

        public string? this[string key]
        {
            get => _values.TryGetValue(key, out var val) ? val : null;
            set => _values[key] = value;
        }

        public IEnumerable<IConfigurationSection> GetChildren() => [];
        public IChangeToken GetReloadToken() => new DummyChangeToken();
        public IConfigurationSection GetSection(string key) => new InMemoryTestSection(this, key);

        private sealed class InMemoryTestSection : IConfigurationSection
        {
            private readonly InMemoryTestConfiguration _root;
            private readonly string _path;

            public InMemoryTestSection(InMemoryTestConfiguration root, string path)
            {
                _root = root;
                _path = path;
            }

            public string Key => _path.Contains(':') ? _path[(_path.LastIndexOf(':') + 1)..] : _path;
            public string Path => _path;
            public string? Value
            {
                get => _root[_path];
                set => _root[_path] = value;
            }

            public string? this[string key]
            {
                get => _root[$"{_path}:{key}"];
                set => _root[$"{_path}:{key}"] = value;
            }

            public IEnumerable<IConfigurationSection> GetChildren()
            {
                var prefix = _path + ":";
                return _root._values.Keys
                    .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .Select(k => k[prefix.Length..].Split(':')[0])
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(child => new InMemoryTestSection(_root, $"{_path}:{child}"));
            }

            public IChangeToken GetReloadToken() => _root.GetReloadToken();
            public IConfigurationSection GetSection(string key) => new InMemoryTestSection(_root, $"{_path}:{key}");
        }

        private sealed class DummyChangeToken : IChangeToken
        {
            public bool HasChanged => false;
            public bool ActiveChangeCallbacks => false;
            public IDisposable RegisterChangeCallback(Action<object?> callback, object? state) => EmptyDisposable.Instance;
            private sealed class EmptyDisposable : IDisposable
            {
                public static readonly EmptyDisposable Instance = new();
                public void Dispose() { }
            }
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _utcTicks;

        public ManualTimeProvider(DateTimeOffset startUtc)
            => _utcTicks = startUtc.UtcTicks;

        public void Advance(TimeSpan delta)
            => Interlocked.Add(ref _utcTicks, delta.Ticks);

        public override DateTimeOffset GetUtcNow()
            => new(Volatile.Read(ref _utcTicks), TimeSpan.Zero);
    }

    private static async Task<string> GetActiveTodaysKeyAsync(ICacheService cache, Guid tenantId, DateTime dateUtc, Guid? doctorId)
    {
        TenantScopedCacheKeys.TryTodaysAppointmentsGenerationKey(tenantId, out var genKey).Should().BeTrue();
        var gen = await cache.GetGenerationAsync(genKey);
        TenantScopedCacheKeys.TryTodaysAppointments(tenantId, dateUtc, doctorId, gen, out var key).Should().BeTrue();
        return key;
    }

    private static async Task<string> GetActiveDoctorsKeyAsync(ICacheService cache, Guid tenantId, MedicalSpecialty specialty, int page, int size)
    {
        TenantScopedCacheKeys.TryDoctorsBySpecialtyGenerationKey(tenantId, out var genKey).Should().BeTrue();
        var gen = await cache.GetGenerationAsync(genKey);
        TenantScopedCacheKeys.TryDoctorsBySpecialty(tenantId, specialty, page, size, gen, out var key).Should().BeTrue();
        return key;
    }

    private static async Task<string> GetActivePatientsKeyAsync(ICacheService cache, Guid tenantId, string? term, int page, int size)
    {
        TenantScopedCacheKeys.TryPatientSearchGenerationKey(tenantId, out var genKey).Should().BeTrue();
        var gen = await cache.GetGenerationAsync(genKey);
        TenantScopedCacheKeys.TryPatientSearch(tenantId, term, page, size, gen, out var key).Should().BeTrue();
        return key;
    }

    private static async Task<string> GetActiveAvailabilityKeyAsync(ICacheService cache, Guid tenantId, Guid doctorId, DateTime date)
    {
        TenantScopedCacheKeys.TryDoctorAvailabilityDoctorGenerationKey(tenantId, doctorId, out var docGenKey).Should().BeTrue();
        TenantScopedCacheKeys.TryDoctorAvailabilityDateGenerationKey(tenantId, doctorId, date, out var dateGenKey).Should().BeTrue();
        var docGen = await cache.GetGenerationAsync(docGenKey);
        var dateGen = await cache.GetGenerationAsync(dateGenKey);
        TenantScopedCacheKeys.TryDoctorAvailability(tenantId, doctorId, date, docGen, dateGen, out var key).Should().BeTrue();
        return key;
    }

    private static RedisCacheService CreateInMemoryBackedRedisCacheService(
        ConcurrentDictionary<string, RedisValue>? sharedStore = null)
    {
        var store = sharedStore ?? new ConcurrentDictionary<string, RedisValue>(StringComparer.Ordinal);
        var dbMock = new Mock<IDatabase>();
        dbMock.SetupGet(d => d.Database).Returns(0);

        bool TryWrite(RedisKey k, RedisValue v, When when)
        {
            var key = k.ToString();
            if (when == When.NotExists)
                return store.TryAdd(key, v);
            store[key] = v;
            return true;
        }

        dbMock.Setup(d => d.StringSetAsync(
                It.IsAny<RedisKey>(),
                It.IsAny<RedisValue>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<When>()))
            .ReturnsAsync((RedisKey k, RedisValue v, TimeSpan? _, When when) => TryWrite(k, v, when));

        dbMock.Setup(d => d.StringSetAsync(
                It.IsAny<RedisKey>(),
                It.IsAny<RedisValue>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<bool>(),
                It.IsAny<When>(),
                It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey k, RedisValue v, TimeSpan? _, bool _, When when, CommandFlags _) => TryWrite(k, v, when));

        dbMock.Setup(d => d.StringSetAsync(
                It.IsAny<RedisKey>(),
                It.IsAny<RedisValue>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<When>(),
                It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey k, RedisValue v, TimeSpan? _, When when, CommandFlags _) => TryWrite(k, v, when));

        dbMock.Setup(d => d.StringGetAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey k, CommandFlags _) => store.TryGetValue(k.ToString(), out var v) ? v : RedisValue.Null);

        dbMock.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey k, CommandFlags flags) => store.TryRemove(k.ToString(), out _));

        var muxMock = new Mock<IConnectionMultiplexer>();
        muxMock.Setup(m => m.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(dbMock.Object);
        return new RedisCacheService(muxMock.Object);
    }

    private sealed class MutableCurrentUserService : ICurrentUserService
    {
        public MutableCurrentUserService(Guid tenantId) => TenantId = tenantId;
        public Guid? UserId => Guid.NewGuid();
        public Guid TenantId { get; set; }
        public string? Email => "tester@mediqueue.test";
        public string? Role => "Admin";
        public Guid? PatientId => null;
        public Guid? DoctorId => null;
        public bool IsAuthenticated => TenantId != Guid.Empty;
        public bool IsInRole(string role) => string.Equals(role, Role, StringComparison.OrdinalIgnoreCase);
    }

    private static Appointment CreateAppointment(Guid tenantId, Guid doctorId, DateTime scheduledAt, string complaint)
    {
        var appt = Appointment.Book(
            Guid.NewGuid(),
            doctorId,
            tenantId == Guid.Empty ? Guid.NewGuid() : tenantId,
            scheduledAt,
            30,
            AppointmentPriority.Routine,
            VisitType.InPerson,
            complaint);
        appt.TenantId = tenantId;
        return appt;
    }

    private static Doctor CreateDoctor(Guid tenantId, string firstName, string lastName, MedicalSpecialty specialty, string license)
    {
        var doc = Doctor.Create(
            new PersonName(firstName, lastName),
            specialty,
            license,
            new ContactInfo("01012345678", $"{firstName.ToLowerInvariant()}@clinic.test"),
            new Money(200),
            new Money(100));
        doc.TenantId = tenantId;
        return doc;
    }

    private static Doctor CreateDoctorWithShift(Guid tenantId, Guid doctorId, DayOfWeek day, TimeOnly start, TimeOnly end, int slotMinutes)
    {
        var doc = CreateDoctor(tenantId, "Doc", "Shift", MedicalSpecialty.GeneralPractice, "LIC-" + doctorId.ToString("N")[..6]);
        SetEntityId(doc, doctorId);
        doc.AddWorkingShift(new WorkingShift(day, start, end, slotMinutes));
        return doc;
    }

    private static Patient CreatePatient(Guid tenantId, string firstName, string lastName, string nationalId, DateOnly? dob = null)
    {
        var patient = Patient.Register(
            new PersonName(firstName, lastName),
            dob ?? new DateOnly(1990, 1, 1),
            Gender.Male,
            BloodType.OPos,
            nationalId,
            new ContactInfo("01012345678", $"{firstName.ToLowerInvariant()}@patient.test"),
            new Address("1 Main St", "Cairo", "Cairo"),
            MaritalStatus.Single);
        patient.TenantId = tenantId;
        return patient;
    }

    private static void SetEntityId(MediQueue.Domain.Common.BaseEntity entity, Guid id)
    {
        var field = typeof(MediQueue.Domain.Common.BaseEntity)
            .GetField("<Id>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        field?.SetValue(entity, id);
    }

    private static Mock<IMapper> CreateDoctorMapperMock()
    {
        var mapper = new Mock<IMapper>();
        mapper.Setup(m => m.Map<DoctorSummaryDto>(It.IsAny<Doctor>()))
            .Returns((Doctor d) => new DoctorSummaryDto
            {
                Id = d.Id,
                FullName = d.PersonName.FullName,
                Specialty = d.Specialty,
                ConsultationFee = d.ConsultationFee.Amount,
                YearsOfExperience = d.YearsOfExperience,
                IsAvailable = d.IsAvailable
            });
        mapper.Setup(m => m.Map<WorkingShiftDto>(It.IsAny<WorkingShift>()))
            .Returns((WorkingShift s) => new WorkingShiftDto
            {
                DayOfWeek = s.DayOfWeek,
                StartTime = s.StartTime,
                EndTime = s.EndTime,
                SlotDurationMinutes = s.SlotDurationMinutes
            });
        return mapper;
    }

    private static Mock<IMapper> CreatePatientMapperMock()
    {
        var mapper = new Mock<IMapper>();
        mapper.Setup(m => m.Map<PatientSummaryDto>(It.IsAny<Patient>()))
            .Returns((Patient p) => new PatientSummaryDto
            {
                Id = p.Id,
                FullName = p.PersonName.FullName,
                NationalId = p.NationalId,
                MedicalRecordNumber = p.MedicalRecordNumber,
                Phone = p.ContactInfo.Phone,
                DateOfBirth = p.DateOfBirth,
                BloodType = p.BloodType,
                IsActive = p.IsActive
            });
        mapper.Setup(m => m.Map<PatientDto>(It.IsAny<Patient>()))
            .Returns((Patient p) => new PatientDto
            {
                Id = p.Id,
                FullName = p.PersonName.FullName,
                NationalId = p.NationalId,
                MedicalRecordNumber = p.MedicalRecordNumber,
                Phone = p.ContactInfo.Phone,
                DateOfBirth = p.DateOfBirth,
                BloodType = p.BloodType,
                IsActive = p.IsActive
            });
        return mapper;
    }
}
