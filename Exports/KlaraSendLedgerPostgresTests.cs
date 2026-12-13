// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// PostgreSQL proof for the KLARA send ledger (no KLARA call anywhere): the migration creates both tables, the partial
/// unique index refuses a second blocking row (Pending, Sent, Uncertain, ResolvedSent) for the same person, month and
/// code as DatabaseUpdateException.IsDuplicate through the UnitOfWork, while Rejected, ResolvedNotSent and soft-deleted
/// rows do not block; the conditional claim of a run and the conditional clearing of a row succeed exactly once; GetBlockingAsync, GetOpenAsync and
/// GetByRunAsync translate on Npgsql. Test rows carry the INTEGRATION_TEST_ prefix in their actor columns and are removed by their
/// own run ids or by that prefix.
/// </summary>

using Klacks.Api.Domain.Enums;
using Klacks.Api.Domain.Exceptions;
using Klacks.Api.Domain.Models.Exports.Klara;
using Klacks.Api.Domain.Models.Exports.Payroll;
using Klacks.Api.Infrastructure.Persistence;
using Klacks.Api.Infrastructure.Repositories.Exports;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NUnit.Framework;
using Shouldly;

namespace Klacks.IntegrationTest.Exports;

[TestFixture]
[Category("RealDatabase")]
public class KlaraSendLedgerPostgresTests
{
    private const string Prefix = "INTEGRATION_TEST_KlaraLedger_";
    private const string Code = "1005";

    private static readonly DateOnly Month = new(2037, 3, 1);

    private readonly List<Guid> _runIds = [];
    private DataBaseContext _context = null!;
    private UnitOfWork _unitOfWork = null!;
    private KlaraSendLedgerRepository _ledger = null!;
    private KlaraSendRunRepository _runs = null!;

    [SetUp]
    public async Task SetUp()
    {
        var connectionString = Environment.GetEnvironmentVariable("DATABASE_URL")
            ?? "Host=localhost;Port=5434;Database=klacks;Username=postgres;Password=admin";
        var options = new DbContextOptionsBuilder<DataBaseContext>()
            .UseNpgsql(connectionString)
            .UseSnakeCaseNamingConvention()
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;

        _context = new DataBaseContext(options, Substitute.For<IHttpContextAccessor>());
        await _context.Database.MigrateAsync();
        _unitOfWork = new UnitOfWork(_context, Substitute.For<ILogger<UnitOfWork>>());
        _ledger = new KlaraSendLedgerRepository(_context);
        _runs = new KlaraSendRunRepository(_context);
    }

    [TearDown]
    public async Task TearDown()
    {
        _context.ChangeTracker.Clear();
        await _context.KlaraSendLedgerEntry.IgnoreQueryFilters()
            .Where(e => _runIds.Contains(e.RunId) || e.SentBy.StartsWith(Prefix))
            .ExecuteDeleteAsync();
        await _context.KlaraSendRun.IgnoreQueryFilters()
            .Where(r => _runIds.Contains(r.Id) || r.RequestedBy.StartsWith(Prefix))
            .ExecuteDeleteAsync();
        await _context.DisposeAsync();
    }

    [Test]
    public async Task ASecondBlockingRow_ForTheSamePersonMonthAndCode_IsADuplicate()
    {
        var run = await NewRunAsync();
        var person = Guid.NewGuid();
        await _ledger.AddAsync(NewEntry(run, person, KlaraLedgerState.Pending));
        await _unitOfWork.CompleteAsync();

        await _ledger.AddAsync(NewEntry(run, person, KlaraLedgerState.Pending));
        var thrown = await Should.ThrowAsync<DatabaseUpdateException>(() => _unitOfWork.CompleteAsync());

        thrown.IsDuplicate.ShouldBeTrue();
    }

    [TestCase(KlaraLedgerState.Rejected)]
    [TestCase(KlaraLedgerState.ResolvedNotSent)]
    public async Task ANonBlockingRow_DoesNotBlockANewSend(KlaraLedgerState earlier)
    {
        var run = await NewRunAsync();
        var person = Guid.NewGuid();
        await _ledger.AddAsync(NewEntry(run, person, earlier));
        await _unitOfWork.CompleteAsync();

        await _ledger.AddAsync(NewEntry(run, person, KlaraLedgerState.Pending));
        await _unitOfWork.CompleteAsync();

        var blocking = await _ledger.GetBlockingAsync([person], Month, Month);
        blocking.ShouldHaveSingleItem().State.ShouldBe(KlaraLedgerState.Pending);
    }

    [Test]
    public async Task ASoftDeletedRow_DoesNotBlock_AndAnotherCodeOrMonthIsFree()
    {
        var run = await NewRunAsync();
        var person = Guid.NewGuid();
        var deleted = NewEntry(run, person, KlaraLedgerState.Sent);
        deleted.IsDeleted = true;
        deleted.DeletedTime = DateTime.UtcNow;
        await _ledger.AddAsync(deleted);
        await _ledger.AddAsync(NewEntry(run, person, KlaraLedgerState.Sent, code: "1100"));
        await _ledger.AddAsync(NewEntry(run, person, KlaraLedgerState.Sent, month: Month.AddMonths(1)));
        await _unitOfWork.CompleteAsync();

        await _ledger.AddAsync(NewEntry(run, person, KlaraLedgerState.Sent));
        await _unitOfWork.CompleteAsync();
    }

    [Test]
    public async Task UpdatingAPendingRowToUncertain_StaysTheOnlyBlockingRow_AndIsOpen()
    {
        var run = await NewRunAsync();
        var person = Guid.NewGuid();
        var entry = NewEntry(run, person, KlaraLedgerState.Pending);
        await _ledger.AddAsync(entry);
        await _unitOfWork.CompleteAsync();

        entry.State = KlaraLedgerState.Uncertain;
        _ledger.Update(entry);
        await _unitOfWork.CompleteAsync();
        _context.ChangeTracker.Clear();

        (await _ledger.GetOpenAsync()).ShouldContain(e => e.Id == entry.Id && e.State == KlaraLedgerState.Uncertain);
        (await _ledger.GetBlockingAsync([person], Month, Month)).ShouldHaveSingleItem().Id.ShouldBe(entry.Id);
    }

    [Test]
    public async Task AResolve_SucceedsOnce_AndAResolvedSentRowStillBlocks()
    {
        var run = await NewRunAsync();
        var person = Guid.NewGuid();
        var entry = NewEntry(run, person, KlaraLedgerState.Uncertain);
        await _ledger.AddAsync(entry);
        await _unitOfWork.CompleteAsync();

        var first = await _ledger.TryResolveAsync(
            entry.Id, KlaraLedgerState.Uncertain, KlaraLedgerState.ResolvedSent, Prefix + "admin1", DateTime.UtcNow, "found");
        var second = await _ledger.TryResolveAsync(
            entry.Id, KlaraLedgerState.Uncertain, KlaraLedgerState.ResolvedNotSent, Prefix + "admin2", DateTime.UtcNow, "not found");

        first.ShouldBeTrue();
        second.ShouldBeFalse();
        _context.ChangeTracker.Clear();
        var stored = await _context.KlaraSendLedgerEntry.AsNoTracking().SingleAsync(e => e.Id == entry.Id);
        stored.State.ShouldBe(KlaraLedgerState.ResolvedSent);
        stored.ResolvedBy.ShouldBe(Prefix + "admin1");

        await _ledger.AddAsync(NewEntry(run, person, KlaraLedgerState.Pending));
        var thrown = await Should.ThrowAsync<DatabaseUpdateException>(() => _unitOfWork.CompleteAsync());
        thrown.IsDuplicate.ShouldBeTrue();
    }

    [Test]
    public async Task GetByRun_ReturnsOnlyTheRowsOfThatRun_OldestFirst()
    {
        var run = await NewRunAsync();
        var other = await NewRunAsync();
        var later = NewEntry(run, Guid.NewGuid(), KlaraLedgerState.Sent);
        var earlier = NewEntry(run, Guid.NewGuid(), KlaraLedgerState.Uncertain);
        earlier.AttemptedAt = later.AttemptedAt.AddMinutes(-1);
        await _ledger.AddAsync(later);
        await _ledger.AddAsync(earlier);
        await _ledger.AddAsync(NewEntry(other, Guid.NewGuid(), KlaraLedgerState.Sent));
        await _unitOfWork.CompleteAsync();
        _context.ChangeTracker.Clear();

        var rows = await _ledger.GetByRunAsync(run.Id);

        rows.Select(r => r.Id).ShouldBe([earlier.Id, later.Id]);
    }

    [Test]
    public async Task ARun_IsClaimedExactlyOnce()
    {
        var run = await NewRunAsync();

        var first = await _runs.TryClaimAsync(run.Id, Prefix + "sender", DateTime.UtcNow);
        var second = await _runs.TryClaimAsync(run.Id, Prefix + "sender", DateTime.UtcNow);

        first.ShouldBeTrue();
        second.ShouldBeFalse();
        _context.ChangeTracker.Clear();
        var stored = await _context.KlaraSendRun.AsNoTracking().SingleAsync(r => r.Id == run.Id);
        stored.State.ShouldBe(KlaraSendRunState.Sending);
        stored.SentBy.ShouldBe(Prefix + "sender");
        stored.PlannedLinesJson.ShouldContain("1005");
    }

    private async Task<KlaraSendRun> NewRunAsync()
    {
        var run = new KlaraSendRun
        {
            Id = Guid.NewGuid(),
            StartDate = Month,
            EndDate = Month.AddMonths(1).AddDays(-1),
            State = KlaraSendRunState.Previewed,
            RequestedBy = Prefix + "requester",
            PreviewedAt = DateTime.UtcNow,
            PlanHash = new string('a', 64),
            SourceHash = new string('b', 64),
            PlannedLinesJson = "[{\"code\":\"1005\"}]",
            PlannedLineCount = 1,
        };
        _runIds.Add(run.Id);
        await _runs.AddAsync(run);
        await _unitOfWork.CompleteAsync();
        return run;
    }

    private static KlaraSendLedgerEntry NewEntry(
        KlaraSendRun run, Guid person, KlaraLedgerState state, string code = Code, DateOnly? month = null)
    {
        var start = month ?? Month;
        return new KlaraSendLedgerEntry
        {
            Id = Guid.NewGuid(),
            RunId = run.Id,
            ClientId = person,
            PeriodStart = run.StartDate,
            PeriodEnd = run.EndDate,
            Month = start,
            KlacksSources = "base",
            KlaraCode = code,
            Unit = PayrollQuantityUnit.Hours,
            Quantity = 8.25m,
            KlaraEmployeeId = 7,
            KlaraContractId = 907,
            KlaraPayslipId = 1007,
            State = state,
            ContentHash = new string('c', 64),
            Remark = Prefix + "remark",
            SentBy = Prefix + "sender",
            AttemptedAt = DateTime.UtcNow,
        };
    }
}
