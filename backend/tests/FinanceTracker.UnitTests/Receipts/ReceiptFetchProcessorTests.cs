using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Receipts;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using FinanceTracker.Infrastructure.ExternalProviders.ProverkaChecka;
using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace FinanceTracker.UnitTests.Receipts;

/// <summary>
/// The background fetch decision tree (T4.2.3 / T4.2.4): idempotency, the
/// fail-closed rate-limiter, the retry scheme, terminal dead-lettering, and the
/// success path — all driven through the real <see cref="ReceiptFetchProcessor"/>
/// against an in-memory database with a faked provider, limiter and clock.
/// </summary>
public class ReceiptFetchProcessorTests
{
    private static readonly Guid UserId = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly DateTimeOffset Now = new(2026, 6, 16, 10, 0, 0, TimeSpan.Zero);

    private sealed record StubCurrentUser(Guid? UserId, bool IsAdmin) : ICurrentUserService;

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Harness
    {
        public AppDbContext Db { get; }
        public Mock<IReceiptProvider> Provider { get; } = new(MockBehavior.Strict);
        public Mock<IReceiptRateLimiter> RateLimiter { get; } = new(MockBehavior.Strict);
        public Mock<IReceiptDeadLetterQueue> DeadLetters { get; } = new();
        public Mock<IReceiptFeatureGate> FeatureGate { get; } = new();
        public ReceiptFetchProcessor Processor { get; }

        public Harness(string dbName, IReceiptProvider? provider = null)
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(dbName)
                .Options;
            Db = new AppDbContext(options, new StubCurrentUser(null, IsAdmin: true));

            FeatureGate.Setup(g => g.IsScanningEnabled).Returns(true); // enabled by default

            Processor = new ReceiptFetchProcessor(
                Db,
                new UnitOfWork(Db),
                provider ?? Provider.Object,
                RateLimiter.Object,
                DeadLetters.Object,
                FeatureGate.Object,
                new FixedTimeProvider(Now),
                NullLogger<ReceiptFetchProcessor>.Instance);
        }

        public Receipt SeedPending()
        {
            var receipt = Receipt.CreateForQrScan(
                UserId, 34_993, Now, "t=20200924T1837&s=349.93&fn=1&i=2&fp=3&n=1");
            Db.Receipts.Add(receipt);

            // Mirror the scan flow: a Pending accrual linked to the receipt, carrying
            // the "loading" placeholder description until the fetch completes.
            var accrual = new Accrual(
                UserId, 349.93m, Now, AccrualType.Expense,
                description: Accrual.PendingReceiptDescription);
            accrual.SetReceipt(receipt.Id);
            Db.Accruals.Add(accrual);

            Db.SaveChanges();
            return receipt;
        }

        public Accrual ReloadAccrualByReceipt(Guid receiptId) =>
            Db.Accruals.IgnoreQueryFilters().AsNoTracking().Single(a => a.ReceiptId == receiptId);

        public void AllowQuota() =>
            RateLimiter.Setup(r => r.TryAcquireAsync(UserId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(RateLimitDecision.Allowed);

        public Receipt Reload(Guid id) =>
            Db.Receipts.IgnoreQueryFilters().AsNoTracking().Single(r => r.Id == id);
    }

    private static ReceiptFetchResult Success() =>
        ReceiptFetchResult.Successful(
            new ReceiptData("Org", "Addr", "7700000000", "Cashier", 1, "42",
                34_993, TaxationType.Usn, 100, "fn", "fp", []),
            "{\"json\":true}");

    [Theory]
    [InlineData(RateLimitDecision.Allowed, ReceiptFetchProcessingStatus.Rescheduled, 1, 1)]
    [InlineData(RateLimitDecision.GlobalQuotaExceeded, ReceiptFetchProcessingStatus.Deferred, 0, 0)]
    [InlineData(RateLimitDecision.UserQuotaExceeded, ReceiptFetchProcessingStatus.Deferred, 0, 0)]
    [InlineData(RateLimitDecision.LimiterUnavailable, ReceiptFetchProcessingStatus.Paused, 0, 0)]
    public async Task ProviderHttp503_OnlySendsAfterQuotaApproval(
        RateLimitDecision decision, ReceiptFetchProcessingStatus expected, int sends, int attempts)
    {
        var handler = new CountingHandler();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ReceiptProvider:Token"] = "test-token",
            ["ReceiptProvider:BaseUrl"] = "http://localhost/",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReceiptProvider(config);
        services.ConfigureAll<HttpClientFactoryOptions>(options =>
            options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = handler));
        using var container = services.BuildServiceProvider();
        using var scope = container.CreateScope();
        var h = new Harness($"{nameof(ProviderHttp503_OnlySendsAfterQuotaApproval)}-{decision}",
            scope.ServiceProvider.GetRequiredService<IReceiptProvider>());
        var receipt = h.SeedPending();
        h.RateLimiter.Setup(r => r.TryAcquireAsync(UserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(decision);

        var result = await h.Processor.ProcessAsync(receipt.Id);

        Assert.Equal(expected, result.Status);
        Assert.Equal(sends, handler.Sends);
        Assert.Equal(attempts, h.Reload(receipt.Id).FetchAttempts);
        if (decision == RateLimitDecision.Allowed)
            Assert.Equal(TimeSpan.FromHours(6), result.RetryDelay);
        h.RateLimiter.Verify(r => r.TryAcquireAsync(UserId, It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Sends { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Sends++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        }
    }

    [Theory]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ProviderRedirect_DoesNotSendAnotherPost(int statusCode)
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        socket.Stop();
        listener.Start();
        using var stop = new CancellationTokenSource();
        var requests = 0;
        var server = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var context = await listener.GetContextAsync().WaitAsync(stop.Token);
                    Interlocked.Increment(ref requests);
                    context.Response.StatusCode = statusCode;
                    context.Response.RedirectLocation = $"http://127.0.0.1:{port}/redirect";
                    context.Response.Close();
                }
            }
            catch (OperationCanceledException) { }
        });

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ReceiptProvider:Token"] = "test-token",
            ["ReceiptProvider:BaseUrl"] = $"http://127.0.0.1:{port}/",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReceiptProvider(config);
        using var container = services.BuildServiceProvider();
        using var scope = container.CreateScope();
        var h = new Harness($"{nameof(ProviderRedirect_DoesNotSendAnotherPost)}-{statusCode}",
            scope.ServiceProvider.GetRequiredService<IReceiptProvider>());
        var receipt = h.SeedPending();
        h.AllowQuota();

        try
        {
            var result = await h.Processor.ProcessAsync(receipt.Id);
            Assert.Equal(ReceiptFetchProcessingStatus.Rescheduled, result.Status);
            Assert.Equal(1, requests);
            Assert.Equal(1, h.Reload(receipt.Id).FetchAttempts);
        }
        finally
        {
            stop.Cancel();
            await server;
        }
    }

    [Fact]
    public async Task Success_MarksFetched_AndDoesNotDeadLetterOrReschedule()
    {
        var h = new Harness(nameof(Success_MarksFetched_AndDoesNotDeadLetterOrReschedule));
        var receipt = h.SeedPending();
        h.AllowQuota();
        h.Provider.Setup(p => p.GetReceiptAsync(receipt.QrRaw!, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Success());

        var result = await h.Processor.ProcessAsync(receipt.Id);

        Assert.Equal(ReceiptFetchProcessingStatus.Completed, result.Status);
        var saved = h.Reload(receipt.Id);
        Assert.Equal(ReceiptFetchStatus.Fetched, saved.FetchStatus);
        Assert.Equal("Org", saved.Organization);
        Assert.Equal(1, saved.FetchAttempts);
        h.DeadLetters.Verify(d => d.SendAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        // The linked accrual's "loading" placeholder is replaced with the merchant
        // name and its amount synced to the fiscal total (34_993 kopecks).
        var accrual = h.ReloadAccrualByReceipt(receipt.Id);
        Assert.Equal("Org", accrual.Description);
        Assert.Equal(349.93m, accrual.Amount);
    }

    [Fact]
    public async Task NotYetAvailable_ReschedulesWithSixHourDelay_StaysPending()
    {
        var h = new Harness(nameof(NotYetAvailable_ReschedulesWithSixHourDelay_StaysPending));
        var receipt = h.SeedPending();
        h.AllowQuota();
        h.Provider.Setup(p => p.GetReceiptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ReceiptFetchResult.Failed(ReceiptFetchOutcome.NotYetAvailable));

        var result = await h.Processor.ProcessAsync(receipt.Id);

        Assert.Equal(ReceiptFetchProcessingStatus.Rescheduled, result.Status);
        Assert.Equal(TimeSpan.FromHours(6), result.RetryDelay);
        var saved = h.Reload(receipt.Id);
        Assert.Equal(ReceiptFetchStatus.Pending, saved.FetchStatus);
        Assert.Equal(Now.AddHours(6), saved.NextFetchAt);
        Assert.Equal(1, saved.FetchAttempts);
    }

    [Fact]
    public async Task NotYetAvailable_RepeatedUntilBudgetExhausted_DeadLettersAsRetryLimit()
    {
        var h = new Harness(nameof(NotYetAvailable_RepeatedUntilBudgetExhausted_DeadLettersAsRetryLimit));
        var receipt = h.SeedPending();
        h.AllowQuota();
        h.Provider.Setup(p => p.GetReceiptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ReceiptFetchResult.Failed(ReceiptFetchOutcome.NotYetAvailable));

        // Attempts 1–4 reschedule; the 5th exhausts the budget.
        var delays = new[] { TimeSpan.FromHours(6), TimeSpan.FromDays(1), TimeSpan.FromDays(3), TimeSpan.FromDays(10) };
        for (var i = 0; i < delays.Length; i++)
        {
            var r = await h.Processor.ProcessAsync(receipt.Id);
            Assert.Equal(ReceiptFetchProcessingStatus.Rescheduled, r.Status);
            Assert.Equal(delays[i], r.RetryDelay);
        }

        var final = await h.Processor.ProcessAsync(receipt.Id);

        Assert.Equal(ReceiptFetchProcessingStatus.DeadLettered, final.Status);
        var saved = h.Reload(receipt.Id);
        Assert.Equal(ReceiptFetchStatus.RetryLimit, saved.FetchStatus);
        Assert.Equal(Receipt.MaxFetchAttempts, saved.FetchAttempts);
        h.DeadLetters.Verify(d => d.SendAsync(receipt.Id, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProviderRetryLimit_Code3_IsTerminalAndDeadLettered()
    {
        var h = new Harness(nameof(ProviderRetryLimit_Code3_IsTerminalAndDeadLettered));
        var receipt = h.SeedPending();
        h.AllowQuota();
        h.Provider.Setup(p => p.GetReceiptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ReceiptFetchResult.Failed(ReceiptFetchOutcome.RetryLimitReached));

        var result = await h.Processor.ProcessAsync(receipt.Id);

        Assert.Equal(ReceiptFetchProcessingStatus.DeadLettered, result.Status);
        Assert.Equal(ReceiptFetchStatus.RetryLimit, h.Reload(receipt.Id).FetchStatus);
        h.DeadLetters.Verify(d => d.SendAsync(receipt.Id, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task InvalidReceipt_Code0_IsTerminalFailedAndDeadLettered()
    {
        var h = new Harness(nameof(InvalidReceipt_Code0_IsTerminalFailedAndDeadLettered));
        var receipt = h.SeedPending();
        h.AllowQuota();
        h.Provider.Setup(p => p.GetReceiptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ReceiptFetchResult.Failed(ReceiptFetchOutcome.Invalid));

        var result = await h.Processor.ProcessAsync(receipt.Id);

        Assert.Equal(ReceiptFetchProcessingStatus.DeadLettered, result.Status);
        Assert.Equal(ReceiptFetchStatus.Failed, h.Reload(receipt.Id).FetchStatus);
        h.DeadLetters.Verify(d => d.SendAsync(receipt.Id, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RetryTooSoon_Code4_BacksOffWithoutSpendingAnAttempt()
    {
        var h = new Harness(nameof(RetryTooSoon_Code4_BacksOffWithoutSpendingAnAttempt));
        var receipt = h.SeedPending();
        h.AllowQuota();
        h.Provider.Setup(p => p.GetReceiptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ReceiptFetchResult.Failed(ReceiptFetchOutcome.RetryTooSoon));

        var result = await h.Processor.ProcessAsync(receipt.Id);

        Assert.Equal(ReceiptFetchProcessingStatus.Rescheduled, result.Status);
        Assert.Equal(TimeSpan.FromMinutes(15), result.RetryDelay);
        var saved = h.Reload(receipt.Id);
        Assert.Equal(ReceiptFetchStatus.Pending, saved.FetchStatus);
        Assert.Equal(0, saved.FetchAttempts); // budget untouched
    }

    [Fact]
    public async Task LimiterUnavailable_FailsClosed_DoesNotCallProvider()
    {
        var h = new Harness(nameof(LimiterUnavailable_FailsClosed_DoesNotCallProvider));
        var receipt = h.SeedPending();
        h.RateLimiter.Setup(r => r.TryAcquireAsync(UserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(RateLimitDecision.LimiterUnavailable);

        var result = await h.Processor.ProcessAsync(receipt.Id);

        Assert.Equal(ReceiptFetchProcessingStatus.Paused, result.Status);
        var saved = h.Reload(receipt.Id);
        Assert.Equal(ReceiptFetchStatus.Pending, saved.FetchStatus);
        Assert.Equal(0, saved.FetchAttempts);
        h.Provider.Verify(p => p.GetReceiptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GlobalQuotaExceeded_DefersToNextUtcDay_DoesNotCallProvider()
    {
        var h = new Harness(nameof(GlobalQuotaExceeded_DefersToNextUtcDay_DoesNotCallProvider));
        var receipt = h.SeedPending();
        h.RateLimiter.Setup(r => r.TryAcquireAsync(UserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(RateLimitDecision.GlobalQuotaExceeded);

        var result = await h.Processor.ProcessAsync(receipt.Id);

        Assert.Equal(ReceiptFetchProcessingStatus.Deferred, result.Status);
        var saved = h.Reload(receipt.Id);
        Assert.Equal(ReceiptFetchStatus.Pending, saved.FetchStatus);
        Assert.Equal(new DateTimeOffset(2026, 6, 17, 0, 0, 0, TimeSpan.Zero), saved.NextFetchAt);
        Assert.Equal(0, saved.FetchAttempts);
        h.Provider.Verify(p => p.GetReceiptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AlreadyFetched_IsIdempotentNoOp()
    {
        var h = new Harness(nameof(AlreadyFetched_IsIdempotentNoOp));
        var receipt = h.SeedPending();
        // Drive it to Fetched first.
        h.AllowQuota();
        h.Provider.Setup(p => p.GetReceiptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Success());
        await h.Processor.ProcessAsync(receipt.Id);
        h.Provider.Invocations.Clear();
        h.RateLimiter.Invocations.Clear();

        var result = await h.Processor.ProcessAsync(receipt.Id);

        Assert.Equal(ReceiptFetchProcessingStatus.Skipped, result.Status);
        h.Provider.Verify(p => p.GetReceiptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        h.RateLimiter.Verify(r => r.TryAcquireAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ScanningDisabled_Pauses_WithoutCallingProviderOrLimiter()
    {
        var h = new Harness(nameof(ScanningDisabled_Pauses_WithoutCallingProviderOrLimiter));
        var receipt = h.SeedPending();
        h.FeatureGate.Setup(g => g.IsScanningEnabled).Returns(false);

        var result = await h.Processor.ProcessAsync(receipt.Id);

        Assert.Equal(ReceiptFetchProcessingStatus.Paused, result.Status);
        var saved = h.Reload(receipt.Id);
        Assert.Equal(ReceiptFetchStatus.Pending, saved.FetchStatus);
        Assert.Equal(0, saved.FetchAttempts);
        h.RateLimiter.Verify(r => r.TryAcquireAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Provider.Verify(p => p.GetReceiptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MissingReceipt_IsSkipped()
    {
        var h = new Harness(nameof(MissingReceipt_IsSkipped));

        var result = await h.Processor.ProcessAsync(Guid.NewGuid());

        Assert.Equal(ReceiptFetchProcessingStatus.Skipped, result.Status);
    }

    [Fact]
    public async Task ProviderThrows_CountsAttemptAndReschedules()
    {
        var h = new Harness(nameof(ProviderThrows_CountsAttemptAndReschedules));
        var receipt = h.SeedPending();
        h.AllowQuota();
        h.Provider.Setup(p => p.GetReceiptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("circuit open"));

        var result = await h.Processor.ProcessAsync(receipt.Id);

        Assert.Equal(ReceiptFetchProcessingStatus.Rescheduled, result.Status);
        Assert.Equal(TimeSpan.FromHours(6), result.RetryDelay);
        var saved = h.Reload(receipt.Id);
        Assert.Equal(ReceiptFetchStatus.Pending, saved.FetchStatus);
        Assert.Equal(1, saved.FetchAttempts);
    }
}
