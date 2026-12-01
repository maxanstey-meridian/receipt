using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CasesApi;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Receipt.EntityFrameworkCore;

namespace Receipt.Tests;

public sealed class ReceiptIntegrationTests : IDisposable
{
    private const string ConnectionString =
        "DataSource=receipt_mvp;Mode=Memory;Cache=Shared;Default Timeout=10";

    private SqliteConnection _keeper = default!;
    private WebApplicationFactory<Program> _factory = default!;
    private HttpClient _client = default!;
    private CasesDbContext _db = default!;
    private IServiceScope _dbScope = default!;
    private LogCapture _logCapture = default!;

    public ReceiptIntegrationTests()
    {
        _logCapture = new LogCapture();
        _keeper = new SqliteConnection(ConnectionString);
        _keeper.Open();

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<CasesDbContext>>();
                services.AddDbContext<CasesDbContext>(options =>
                    options.UseSqlite(ConnectionString)
                );
            });
            builder.ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddProvider(_logCapture);
            });
        });

        _client = _factory.CreateClient();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CasesDbContext>();
            db.Database.EnsureCreated();
        }

        _dbScope = _factory.Services.CreateScope();
        _db = _dbScope.ServiceProvider.GetRequiredService<CasesDbContext>();
    }

    public void Dispose()
    {
        _dbScope?.Dispose();
        _factory?.Dispose();
        _keeper?.Dispose();
    }

    private static string AutoKey() => Guid.NewGuid().ToString();

    [Fact]
    public async Task FirstRequest_CreatesCaseAndReturns201()
    {
        var request = new CreateCaseRequest("Tree dispute", "Neighbor's tree overhangs");
        var key = AutoKey();

        _client.DefaultRequestHeaders.Remove("Idempotency-Key");
        _client.DefaultRequestHeaders.Add("Idempotency-Key", key);

        var response = await _client.PostAsJsonAsync("/cases", request);

        if (response.StatusCode != HttpStatusCode.Created)
        {
            var errorBody = await response.Content.ReadAsStringAsync();
            throw new Xunit.Sdk.XunitException(
                $"Expected 201 but got {(int)response.StatusCode}. Body: {errorBody}"
            );
        }
        response.Headers.Location.Should().NotBeNull();
        response.Headers.Location!.ToString().Should().Match("/cases/*");

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("title").GetString().Should().Be("Tree dispute");

        AssertLogEvent("reserve.new", key, request.Title);
        AssertLogEvent("complete.success", key, request.Title);
        AssertNoRawValues(key, request.Title, request.Description);
    }

    [Fact]
    public async Task DuplicateRequest_ReplaysSameResponse()
    {
        var request = new CreateCaseRequest("Duplicate test", "Testing replay");
        var key = AutoKey();

        _client.DefaultRequestHeaders.Remove("Idempotency-Key");
        _client.DefaultRequestHeaders.Add("Idempotency-Key", key);

        var firstResponse = await _client.PostAsJsonAsync("/cases", request);
        if (firstResponse.StatusCode != HttpStatusCode.Created)
        {
            var errorBody = await firstResponse.Content.ReadAsStringAsync();
            throw new Xunit.Sdk.XunitException(
                $"Expected 201 but got {(int)firstResponse.StatusCode}. Body: {errorBody}"
            );
        }

        var firstBody = await firstResponse.Content.ReadFromJsonAsync<JsonElement>();

        _logCapture.Clear();

        var secondResponse = await _client.PostAsJsonAsync("/cases", request);
        if (secondResponse.StatusCode != firstResponse.StatusCode)
        {
            var errorBody = await secondResponse.Content.ReadAsStringAsync();
            throw new Xunit.Sdk.XunitException(
                $"Expected {(int)firstResponse.StatusCode} but got {(int)secondResponse.StatusCode}. Body: {errorBody}"
            );
        }

        var secondBody = await secondResponse.Content.ReadFromJsonAsync<JsonElement>();

        secondResponse.StatusCode.Should().Be(firstResponse.StatusCode);
        secondResponse.Headers.Location.Should().Be(firstResponse.Headers.Location);

        secondBody
            .GetProperty("id")
            .GetString()
            .Should()
            .Be(firstBody.GetProperty("id").GetString());

        secondBody.GetProperty("title").GetString().Should().Be("Duplicate test");

        AssertLogEvent("reserve.duplicate_completed", key, request.Title);
        AssertLogEvent("replay.success", key, request.Title);
        AssertNoRawValues(key, request.Title, request.Description);
    }

    [Fact]
    public async Task DuplicateKey_DifferentBody_Returns409()
    {
        var key = AutoKey();

        _client.DefaultRequestHeaders.Remove("Idempotency-Key");
        _client.DefaultRequestHeaders.Add("Idempotency-Key", key);

        var firstRequest = new CreateCaseRequest("Original body", "First version");
        var firstResponse = await _client.PostAsJsonAsync("/cases", firstRequest);
        firstResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        _logCapture.Clear();

        var secondRequest = new CreateCaseRequest("Different body", "Second version");
        var secondResponse = await _client.PostAsJsonAsync("/cases", secondRequest);

        secondResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var problem = await secondResponse.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("code").GetString().Should().Be("receipt.fingerprint_mismatch");

        AssertLogEvent("reserve.fingerprint_mismatch", key, firstRequest.Title);
        AssertNoRawValues(
            key,
            firstRequest.Title,
            firstRequest.Description,
            secondRequest.Title,
            secondRequest.Description
        );
    }

    [Fact]
    public async Task DomainWriteAndReceiptCommitTogether()
    {
        var request = new CreateCaseRequest("Atomic test", "Checking transaction boundary");
        var key = AutoKey();

        _client.DefaultRequestHeaders.Remove("Idempotency-Key");
        _client.DefaultRequestHeaders.Add("Idempotency-Key", key);

        var response = await _client.PostAsJsonAsync("/cases", request);
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var caseId = Guid.Parse(body.GetProperty("id").GetString()!);

        var caseRow = await _db.Cases.FindAsync(caseId);
        caseRow.Should().NotBeNull();

        var receipt = await _db.Set<ReceiptRecordEntity>()
            .FirstOrDefaultAsync(r => r.OperationName == "CreateCase" && r.IdempotencyKey == key);
        receipt.Should().NotBeNull();
        receipt!.Status.Should().Be(Receipt.ReceiptStatus.Completed);
    }

    [Fact]
    public async Task CreatedResourceIsRecorded()
    {
        var request = new CreateCaseRequest("Resource test", "Checking primary resource capture");
        var key = AutoKey();

        _client.DefaultRequestHeaders.Remove("Idempotency-Key");
        _client.DefaultRequestHeaders.Add("Idempotency-Key", key);

        var response = await _client.PostAsJsonAsync("/cases", request);
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var caseId = body.GetProperty("id").GetString();

        var receipt = await _db.Set<ReceiptRecordEntity>()
            .FirstOrDefaultAsync(r => r.OperationName == "CreateCase" && r.IdempotencyKey == key);
        receipt.Should().NotBeNull();
        receipt!.PrimaryResourceType.Should().Be("Case");
        receipt.PrimaryResourceId.Should().Be(caseId);

        var consequence = await _db.Set<ReceiptConsequenceEntity>()
            .FirstOrDefaultAsync(c => c.ReceiptId == receipt.Id);
        consequence.Should().NotBeNull();
        consequence!.Kind.Should().Be("CreatedResource");
        consequence.TypeName.Should().Be("Case");
        consequence.Resource.Should().Be(caseId);
        consequence.Status.Should().Be("Completed");
    }

    [Fact]
    public async Task DuplicateReplay_DoesNotCreateDuplicateEntity()
    {
        var request = new CreateCaseRequest("No duplicate", "Testing consequence suppression");
        var key = AutoKey();

        _client.DefaultRequestHeaders.Remove("Idempotency-Key");
        _client.DefaultRequestHeaders.Add("Idempotency-Key", key);

        var firstResponse = await _client.PostAsJsonAsync("/cases", request);
        firstResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        var secondResponse = await _client.PostAsJsonAsync("/cases", request);
        secondResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        var caseCount = await _db.Cases.CountAsync();
        caseCount.Should().Be(1);

        var consequenceCount = await _db.Set<ReceiptConsequenceEntity>().CountAsync();
        consequenceCount.Should().Be(1);
    }

    [Fact]
    public async Task ServerError_IsNotStored_AndRetrySucceeds()
    {
        var key = AutoKey();

        _client.DefaultRequestHeaders.Remove("Idempotency-Key");
        _client.DefaultRequestHeaders.Add("Idempotency-Key", key);

        var failingRequest = new CreateCaseRequest("__throw__", "This should fail");
        var failResponse = await _client.PostAsJsonAsync("/cases", failingRequest);

        failResponse.StatusCode.Should().Be(HttpStatusCode.InternalServerError);

        var receipt = await _db.Set<ReceiptRecordEntity>()
            .FirstOrDefaultAsync(r => r.OperationName == "CreateCase" && r.IdempotencyKey == key);
        receipt.Should().BeNull();

        var retryRequest = new CreateCaseRequest("Retry after failure", "This should succeed");
        var retryResponse = await _client.PostAsJsonAsync("/cases", retryRequest);

        retryResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        var receiptAfterRetry = await _db.Set<ReceiptRecordEntity>()
            .FirstOrDefaultAsync(r => r.OperationName == "CreateCase" && r.IdempotencyKey == key);
        receiptAfterRetry.Should().NotBeNull();
        receiptAfterRetry!.Status.Should().Be(Receipt.ReceiptStatus.Completed);
    }

    [Fact]
    public async Task MissingKey_Returns400()
    {
        var request = new CreateCaseRequest("No key", "This should fail");

        _client.DefaultRequestHeaders.Remove("Idempotency-Key");

        var response = await _client.PostAsJsonAsync("/cases", request);

        var bodyText = await response.Content.ReadAsStringAsync();
        if (response.StatusCode != HttpStatusCode.BadRequest)
        {
            throw new Xunit.Sdk.XunitException(
                $"Expected 400 but got {(int)response.StatusCode}. Body: {bodyText}"
            );
        }

        var problem = JsonSerializer.Deserialize<JsonElement>(bodyText);
        problem.GetProperty("code").GetString().Should().Be("receipt.key_required");
    }

    [Fact]
    public async Task ExpiredReceiptsAreCleanedUp()
    {
        var key = AutoKey();

        _client.DefaultRequestHeaders.Remove("Idempotency-Key");
        _client.DefaultRequestHeaders.Add("Idempotency-Key", key);

        var request = new CreateCaseRequest("Expiry test", "Will be expired");
        var response = await _client.PostAsJsonAsync("/cases", request);
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var receipt = await _db.Set<ReceiptRecordEntity>().FirstAsync(r => r.IdempotencyKey == key);

        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<Receipt.IReceiptStore>();
        var deleted = await store.DeleteExpiredAsync(
            DateTimeOffset.UtcNow.AddMinutes(1),
            500,
            default
        );

        deleted.Should().Be(0);

        var futureDeleted = await store.DeleteExpiredAsync(
            DateTimeOffset.UtcNow.AddDays(2),
            500,
            default
        );
        futureDeleted.Should().Be(1);
    }

    [Fact]
    public async Task DeleteExpiredAsync_DoesNotDeleteReceiptExpiringLaterToday()
    {
        // Pin the evaluation instant to noon UTC so both expiry timestamps are on the same
        // calendar day regardless of when the test runs; the old string comparison deleted
        // every receipt whose expiry fell on the evaluation date.
        var now = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var expired = NewCleanupReceipt("cleanup-expired", now.AddHours(-1), now);
        var futureToday = NewCleanupReceipt("cleanup-future-today", now.AddHours(1), now);

        _db.Set<ReceiptRecordEntity>().AddRange(expired, futureToday);
        await _db.SaveChangesAsync();

        var store = _dbScope.ServiceProvider.GetRequiredService<Receipt.IReceiptStore>();
        var deleted = await store.DeleteExpiredAsync(now, 500, default);

        deleted.Should().Be(1);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<CasesDbContext>();
        (await verifyDb.Set<ReceiptRecordEntity>().AnyAsync(r => r.Id == futureToday.Id))
            .Should()
            .BeTrue("a receipt that expires later today is not expired yet");
        (await verifyDb.Set<ReceiptRecordEntity>().AnyAsync(r => r.Id == expired.Id))
            .Should()
            .BeFalse();
    }

    private static ReceiptRecordEntity NewCleanupReceipt(
        string key,
        DateTimeOffset expiresAt,
        DateTimeOffset now
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            OperationName = "CleanupTest",
            ScopeKey = "",
            IdempotencyKey = key,
            FingerprintHash = "hash",
            Status = Receipt.ReceiptStatus.Completed,
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = expiresAt,
        };

    [Fact]
    public async Task ConcurrentDuplicate_HandlerExecutesOnce_BothGetSameResponse()
    {
        var request = new CreateCaseRequest("Concurrent", "Real concurrency test");
        var key = AutoKey();

        _client.DefaultRequestHeaders.Remove("Idempotency-Key");
        _client.DefaultRequestHeaders.Add("Idempotency-Key", key);

        var task1 = _client.PostAsJsonAsync("/cases", request);
        var task2 = _client.PostAsJsonAsync("/cases", request);

        var responses = await Task.WhenAll(task1, task2);

        if (responses[0].StatusCode != HttpStatusCode.Created)
        {
            var body = await responses[0].Content.ReadAsStringAsync();
            throw new Xunit.Sdk.XunitException(
                $"Response 0 expected 201 but got {(int)responses[0].StatusCode}. Body: {body}"
            );
        }
        if (responses[1].StatusCode != HttpStatusCode.Created)
        {
            var body = await responses[1].Content.ReadAsStringAsync();
            throw new Xunit.Sdk.XunitException(
                $"Response 1 expected 201 but got {(int)responses[1].StatusCode}. Body: {body}"
            );
        }

        var body1 = await responses[0].Content.ReadFromJsonAsync<JsonElement>();
        var body2 = await responses[1].Content.ReadFromJsonAsync<JsonElement>();

        body1.GetProperty("id").GetString().Should().Be(body2.GetProperty("id").GetString());
        body1.GetProperty("title").GetString().Should().Be("Concurrent");

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<CasesDbContext>();
        var caseCount = await verifyDb.Cases.CountAsync();
        caseCount.Should().Be(1);
    }

    [Fact]
    public async Task MeterInstruments_Fire_OnEachLifecyclePath()
    {
        using var capture = new MetricCapture();

        var req1 = new CreateCaseRequest("Meter reserve", "First");
        var key1 = AutoKey();
        _client.DefaultRequestHeaders.Remove("Idempotency-Key");
        _client.DefaultRequestHeaders.Add("Idempotency-Key", key1);
        (await _client.PostAsJsonAsync("/cases", req1))
            .StatusCode.Should()
            .Be(HttpStatusCode.Created);

        (await _client.PostAsJsonAsync("/cases", req1))
            .StatusCode.Should()
            .Be(HttpStatusCode.Created);

        var key2 = AutoKey();
        _client.DefaultRequestHeaders.Remove("Idempotency-Key");
        _client.DefaultRequestHeaders.Add("Idempotency-Key", key2);
        (await _client.PostAsJsonAsync("/cases", new CreateCaseRequest("Second", "Body")))
            .StatusCode.Should()
            .Be(HttpStatusCode.Created);

        _client.DefaultRequestHeaders.Remove("Idempotency-Key");
        _client.DefaultRequestHeaders.Add("Idempotency-Key", key2);
        (await _client.PostAsJsonAsync("/cases", new CreateCaseRequest("Different", "Body")))
            .StatusCode.Should()
            .Be(HttpStatusCode.Conflict);

        var key3 = AutoKey();
        _client.DefaultRequestHeaders.Remove("Idempotency-Key");
        _client.DefaultRequestHeaders.Add("Idempotency-Key", key3);
        (await _client.PostAsJsonAsync("/cases", new CreateCaseRequest("__bad_request__", "Body")))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);

        var key4 = AutoKey();
        _client.DefaultRequestHeaders.Remove("Idempotency-Key");
        _client.DefaultRequestHeaders.Add("Idempotency-Key", key4);
        (await _client.PostAsJsonAsync("/cases", new CreateCaseRequest("__throw__", "Body")))
            .StatusCode.Should()
            .Be(HttpStatusCode.InternalServerError);

        capture.GetCount("receipt.reserved").Should().Be(4);
        capture.GetCount("receipt.duplicate_completed").Should().Be(1);
        capture.GetCount("receipt.completed").Should().Be(2);
        capture.GetCount("receipt.replayed").Should().Be(1);
        capture.GetCount("receipt.fingerprint_mismatches").Should().Be(1);
        capture.GetCount("receipt.handler_failures").Should().Be(1);
        capture.GetCount("receipt.completion_failures").Should().Be(1);
    }

    private static string? StructuredValue(LogRecord record, string name) =>
        record.State.FirstOrDefault(kvp => kvp.Key == name).Value?.ToString();

    private static string? StructuredEventName(LogRecord record) =>
        StructuredValue(record, "Event");

    private static string HashForLog(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant()[..12];
    }

    private void AssertLogEvent(string eventName, string rawKey, string requestTitle)
    {
        var record = _logCapture.Records.First(r => StructuredEventName(r) == eventName);

        StructuredValue(record, "KeyHash").Should().Be(HashForLog(rawKey));
        StructuredValue(record, "ScopeHash").Should().Be(HashForLog(string.Empty));
        record.Message.Should().Contain(eventName);
        record.Message.Should().NotContain(rawKey);
        record.Message.Should().NotContain(requestTitle);
    }

    private void AssertNoRawValues(params string?[] values)
    {
        foreach (var value in values.Where(v => !string.IsNullOrEmpty(v)))
        {
            foreach (var record in _logCapture.Records)
            {
                record.Message.Should().NotContain(value);

                foreach (var pair in record.State)
                {
                    pair.Value?.ToString().Should().NotContain(value);
                }
            }
        }
    }

    private sealed class MetricCapture : IDisposable
    {
        private readonly MeterListener _listener;
        private readonly ConcurrentDictionary<string, int> _counts = new();

        public MetricCapture()
        {
            _listener = new MeterListener();
            _listener.InstrumentPublished = static (instrument, listener) =>
            {
                if (instrument.Meter.Name == ReceiptMeter.MeterName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<int>(RecordMeasurement);
            _listener.Start();
        }

        private void RecordMeasurement(
            Instrument instrument,
            int measurement,
            ReadOnlySpan<KeyValuePair<string, object?>> tags,
            object? state
        ) => _counts.AddOrUpdate(instrument.Name, measurement, (_, c) => c + measurement);

        public int GetCount(string instrumentName) =>
            _counts.TryGetValue(instrumentName, out var count) ? count : 0;

        public void Dispose() => _listener.Dispose();
    }
}
