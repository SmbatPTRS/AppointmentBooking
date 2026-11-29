using AppointmentBooking.Application.Abstractions;
using AppointmentBooking.Application.Catalog;
using AppointmentBooking.Application.Common;
using AppointmentBooking.Infrastructure.Catalog;
using AppointmentBooking.Infrastructure.Persistence;
using AppointmentBooking.Infrastructure.Repositories;
using AppointmentBooking.IntegrationTests.Fixtures;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AppointmentBooking.IntegrationTests;

[Collection(PostgresCollection.Name)]
public sealed class SharedServiceActivationPoolTests(PostgresFixture fixture)
{
    [Fact]
    public async Task DeactivationCompletesWithOnlyOnePooledConnection()
    {
        await using var setup = await CatalogActivationScenario.Create(fixture);
        await using var source = Pool(1);
        await using var app = Host(setup, source);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Assert.False((await Deactivate(app, setup, timeout.Token)).IsActive);
        await using var verify = fixture.CreateContext();
        Assert.False((await verify.Services.SingleAsync(s => s.Id == setup.ActiveService.Id, timeout.Token)).IsActive);
        Assert.True((await verify.StaffServices.SingleAsync(s => s.Id == setup.Active.Id, timeout.Token)).IsActive);
        Assert.Equal(1L, (await verify.BookingCoordinationRows.SingleAsync(r => r.StaffMemberId == setup.Staff.Id, timeout.Token)).ChangeVersion);
        await using var released = await source.OpenConnectionAsync(timeout.Token);
        await using var probe = new NpgsqlCommand("SELECT 1", released);
        Assert.Equal(1, await probe.ExecuteScalarAsync(timeout.Token));
    }

    [Fact]
    public async Task DeactivationsCompleteWhenAGateWaiterOccupiesTheOtherPoolConnection()
    {
        await using var setup = await CatalogActivationScenario.Create(fixture);
        await using var source = Pool(2);
        var gate = new GatePressure();
        await using var app = Host(setup, source, services => services.AddScoped<ICatalogServiceLock>(p =>
            new ObservedServiceLock(p.GetRequiredService<AppDbContext>(), gate)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var first = Deactivate(app, setup, ct);
        Task<ServiceDto>? second = null;
        Exception?[] errors = [];
        try
        {
            var holder = await AwaitSignal(first, gate.Held.Task, ct);
            second = Deactivate(app, setup, ct);
            var waiter = await AwaitSignal(second, gate.Waiter.Task, ct);
            await using var observer = new NpgsqlConnection(fixture.ConnectionString);
            await observer.OpenAsync(ct);
            while (true)
            {
                Assert.False(second.IsCompleted, "The waiter must retain the pool's second connection at the real gate.");
                await using var query = new NpgsqlCommand("SELECT @holder = ANY(pg_blocking_pids(@waiter))", observer);
                query.Parameters.AddWithValue("holder", holder);
                query.Parameters.AddWithValue("waiter", waiter);
                if ((bool)(await query.ExecuteScalarAsync(ct))!) break;
                await Task.Delay(10, ct);
            }
        }
        catch
        {
            await timeout.CancelAsync();
            throw;
        }
        finally
        {
            gate.Release.TrySetResult();
            errors = await Task.WhenAll(Capture(first), Capture((Task?)second ?? Task.CompletedTask));
        }
        Assert.All(errors, error => Assert.Null(error));
        Assert.False((await first).IsActive);
        Assert.False((await second!).IsActive);
        await using var verify = fixture.CreateContext();
        Assert.False((await verify.Services.SingleAsync(s => s.Id == setup.ActiveService.Id, ct)).IsActive);
        Assert.True((await verify.StaffServices.SingleAsync(s => s.Id == setup.Active.Id, ct)).IsActive);
        // Concurrent authorized requests may both publish before either commits.
        Assert.InRange((await verify.BookingCoordinationRows.SingleAsync(r => r.StaffMemberId == setup.Staff.Id, ct)).ChangeVersion, 1L, 2L);
        Assert.Equal(0L, (await verify.BookingCoordinationRows.SingleAsync(r => r.StaffMemberId == setup.Other.Id, ct)).ChangeVersion);
        await using var releasedFirst = await source.OpenConnectionAsync(ct);
        await using var releasedSecond = await source.OpenConnectionAsync(ct);
    }

    [Fact]
    public async Task OfferingCreatedDuringPublicationIsInvalidatedBeforeTheFinalStatusWrite()
    {
        await using var setup = await CatalogActivationScenario.Create(fixture);
        await using var source = Pool(1);
        var gate = new PublicationGate();
        await using var app = Host(setup, source, services => services.AddScoped<IBookingCoordinationRepository>(p =>
            new PausedPublication(p.GetRequiredService<AppDbContext>(), gate)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var deactivation = Deactivate(app, setup, ct);
        Task<StaffServiceDto>? creation = null;
        Exception? mutationError = null;
        StaffServiceDto? created = null;
        try
        {
            await AwaitSignal(deactivation, gate.Published.Task, ct);
            async Task<StaffServiceDto> Create()
            {
                await using var scope = app.Services.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<OfferingTermsService>().CreateAsync(
                    new Actor(setup.Owner.Id), setup.Other.Id, setup.ActiveService.Id, new(40m, 45), ct);
            }
            creation = Create();
            created = await creation.WaitAsync(ct);
            Assert.False(deactivation.IsCompleted);
            await using var during = fixture.CreateContext();
            Assert.True((await during.Services.SingleAsync(s => s.Id == setup.ActiveService.Id, ct)).IsActive);
            Assert.Equal(0L, (await during.BookingCoordinationRows.SingleAsync(r => r.StaffMemberId == setup.Other.Id, ct)).ChangeVersion);
        }
        catch
        {
            await timeout.CancelAsync();
            throw;
        }
        finally
        {
            gate.Release.TrySetResult();
            var errors = await Task.WhenAll(Capture(deactivation), Capture((Task?)creation ?? Task.CompletedTask));
            mutationError = errors[0];
        }
        Assert.Null(mutationError);
        Assert.False((await deactivation).IsActive);
        await using var verify = fixture.CreateContext();
        Assert.False((await verify.Services.SingleAsync(s => s.Id == setup.ActiveService.Id, ct)).IsActive);
        Assert.True((await verify.StaffServices.SingleAsync(s => s.Id == created!.Id, ct)).IsActive);
        Assert.Equal(1L, (await verify.BookingCoordinationRows.SingleAsync(r => r.StaffMemberId == setup.Staff.Id, ct)).ChangeVersion);
        Assert.Equal(1L, (await verify.BookingCoordinationRows.SingleAsync(r => r.StaffMemberId == setup.Other.Id, ct)).ChangeVersion);
    }

    private NpgsqlDataSource Pool(int maximum) => NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
    {
        MaxPoolSize = maximum,
        Timeout = 2,
        ApplicationName = "catalog-pool-" + Guid.NewGuid()
    }.ConnectionString);

    private static WebApplicationFactory<Program> Host(OfferingOverviewScenario setup, NpgsqlDataSource source,
        Action<IServiceCollection>? configure = null) => setup.Host.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
    {
        services.AddScoped<AppDbContext>(_ => new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(source).Options));
        configure?.Invoke(services);
    }));

    private static async Task<ServiceDto> Deactivate(WebApplicationFactory<Program> app, OfferingOverviewScenario setup, CancellationToken ct)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SharedServiceActivationService>()
            .SetActiveAsync(new Actor(setup.Owner.Id), setup.ActiveService.Id, false, ct);
    }

    private static async Task<int> AwaitSignal(Task operation, Task<int> signal, CancellationToken ct)
    {
        await Task.WhenAny(operation, signal).WaitAsync(ct);
        if (operation.IsCompleted)
        {
            await operation;
            Assert.Fail("Expected the operation to pause at the concurrency barrier.");
        }
        return await signal.WaitAsync(ct);
    }

    private static async Task<Exception?> Capture(Task operation)
    {
        try { await operation; return null; }
        catch (Exception error) { return error; }
    }

    private sealed class GatePressure
    {
        public int Attempts;
        public TaskCompletionSource<int> Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<int> Waiter { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ObservedServiceLock(AppDbContext db, GatePressure gate) : ICatalogServiceLock
    {
        public async Task AcquireAsync(Guid serviceId, CancellationToken ct)
        {
            var attempt = Interlocked.Increment(ref gate.Attempts);
            await db.Database.OpenConnectionAsync(ct);
            var pid = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
            if (attempt == 2) gate.Waiter.TrySetResult(pid);
            await new PostgresCatalogServiceLock(db).AcquireAsync(serviceId, ct);
            if (attempt == 1)
            {
                gate.Held.TrySetResult(pid);
                await gate.Release.Task.WaitAsync(ct);
            }
        }
    }

    private sealed class PublicationGate
    {
        public int Publications;
        public TaskCompletionSource<int> Published { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class PausedPublication(AppDbContext db, PublicationGate gate) : IBookingCoordinationRepository
    {
        private readonly BookingCoordinationRepository real = new(db);
        public async Task IncrementStaffVersionAsync(Guid staffMemberId, CancellationToken ct)
        {
            await real.IncrementStaffVersionAsync(staffMemberId, ct);
            if (Interlocked.Increment(ref gate.Publications) == 1)
            {
                gate.Published.TrySetResult(1);
                await gate.Release.Task.WaitAsync(ct);
            }
        }
        public Task<BookingCoordinationVersions> ReadVersionsAsync(Guid staffMemberId, CancellationToken ct) => real.ReadVersionsAsync(staffMemberId, ct);
        public Task<BookingCoordinationVersions> LockAndReadVersionsAsync(Guid staffMemberId, CancellationToken ct) => real.LockAndReadVersionsAsync(staffMemberId, ct);
        public Task IncrementBusinessVersionAsync(CancellationToken ct) => real.IncrementBusinessVersionAsync(ct);
        public Task LockBusinessAsync(CancellationToken ct) => real.LockBusinessAsync(ct);
    }
}
