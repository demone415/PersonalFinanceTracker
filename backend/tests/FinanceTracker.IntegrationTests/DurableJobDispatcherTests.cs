using System.Text.Json;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Export;
using FinanceTracker.Application.Features.Import;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.BackgroundJobs;
using FinanceTracker.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace FinanceTracker.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class DurableJobDispatcherTests(AccrualPostgresFixture fixture) : IClassFixture<AccrualPostgresFixture>
{
    private sealed record User : ICurrentUserService
    {
        public Guid? UserId => null;
        public bool IsAdmin => true;
    }

    [Fact]
    public async Task FailedEnqueue_IsRetriedAfterRestart_AndOnlyOneDispatcherClaimsRow()
    {
        var owner = Guid.NewGuid();
        var filter = new AccrualExportFilter(AmountMin: 42m);
        var task = new BackgroundTask(owner, BackgroundTaskType.ExportCsv);
        task.SetDispatchPayload(JsonSerializer.Serialize(filter));
        string connection;
        await using (var db = fixture.Context(new User()))
        {
            connection = db.Database.GetConnectionString()!;
            db.BackgroundTasks.Add(task);
            await new UnitOfWork(db).SaveChangesAsync();
        }
        var scheduler = new Mock<IAccrualExportScheduler>();
        scheduler.SetupSequence(x => x.Enqueue(task.Id, filter)).Throws(new InvalidOperationException()).Pass();
        using var provider = new ServiceCollection().AddSingleton(scheduler.Object)
            .AddSingleton(Mock.Of<IAccrualImportScheduler>()).BuildServiceProvider();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Postgres"] = connection }).Build();
        DurableJobDispatcher NewDispatcher() => new(config, provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<DurableJobDispatcher>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => NewDispatcher().DispatchOneAsync(default));
        await using (var db = fixture.Context(new User()))
            Assert.NotNull((await db.BackgroundTasks.IgnoreQueryFilters().SingleAsync(x => x.Id == task.Id)).DispatchPayload);

        var results = await Task.WhenAll(NewDispatcher().DispatchOneAsync(default), NewDispatcher().DispatchOneAsync(default));
        Assert.Single(results, x => x);
        scheduler.Verify(x => x.Enqueue(task.Id, filter), Times.Exactly(2));
        await using var check = fixture.Context(new User());
        Assert.Null((await check.BackgroundTasks.IgnoreQueryFilters().SingleAsync(x => x.Id == task.Id)).DispatchPayload);
    }

    [Fact]
    public async Task MalformedPayload_IsFailed_AndDoesNotBlockLaterTask()
    {
        var bad = new BackgroundTask(Guid.NewGuid(), BackgroundTaskType.ExportCsv);
        bad.SetDispatchPayload("invalid json");
        var good = new BackgroundTask(Guid.NewGuid(), BackgroundTaskType.ImportFns);
        good.SetDispatchPayload("imports/src/private.xlsx");
        string connection;
        await using (var db = fixture.Context(new User()))
        {
            connection = db.Database.GetConnectionString()!;
            db.BackgroundTasks.AddRange(bad, good);
            await new UnitOfWork(db).SaveChangesAsync();
        }
        var scheduler = new Mock<IAccrualImportScheduler>();
        using var provider = new ServiceCollection().AddSingleton(scheduler.Object)
            .AddSingleton(Mock.Of<IAccrualExportScheduler>()).BuildServiceProvider();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Postgres"] = connection }).Build();
        var dispatcher = new DurableJobDispatcher(config, provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<DurableJobDispatcher>.Instance);
        Assert.True(await dispatcher.DispatchOneAsync(default));
        Assert.True(await dispatcher.DispatchOneAsync(default));
        scheduler.Verify(x => x.Enqueue(good.Id, "imports/src/private.xlsx"), Times.Once);
        await using var check = fixture.Context(new User());
        Assert.Equal(BackgroundTaskStatus.Failed, (await check.BackgroundTasks.IgnoreQueryFilters().SingleAsync(x => x.Id == bad.Id)).Status);
    }
}
