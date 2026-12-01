using Microsoft.EntityFrameworkCore;

namespace Receipt.EntityFrameworkCore;

public sealed class EfReceiptStore<TDbContext> : IReceiptStore
    where TDbContext : DbContext
{
    private readonly TDbContext _dbContext;
    private readonly IReceiptClock _clock;

    public EfReceiptStore(TDbContext dbContext, IReceiptClock clock)
    {
        _dbContext = dbContext;
        _clock = clock;
    }

    public async Task<ReservationResult> TryReserveAsync(
        string operationName,
        ScopeKey scopeKey,
        IdempotencyKey idempotencyKey,
        RequestFingerprint fingerprint,
        DateTimeOffset expiresAt,
        CancellationToken ct
    )
    {
        var entity = new ReceiptRecordEntity
        {
            Id = Guid.NewGuid(),
            OperationName = operationName,
            ScopeKey = scopeKey.Value,
            IdempotencyKey = idempotencyKey.Value,
            FingerprintHash = fingerprint.Hash,
            Status = ReceiptStatus.InProgress,
            CreatedAt = _clock.UtcNow,
            UpdatedAt = _clock.UtcNow,
            ExpiresAt = expiresAt,
        };

        _dbContext.Set<ReceiptRecordEntity>().Add(entity);

        try
        {
            await _dbContext.SaveChangesAsync(ct);
            return ReservationResult.Reserved(entity.Id);
        }
        catch (DbUpdateException)
        {
            _dbContext.Entry(entity).State = EntityState.Detached;

            var existing = await _dbContext
                .Set<ReceiptRecordEntity>()
                .FirstOrDefaultAsync(
                    e =>
                        e.OperationName == operationName
                        && e.ScopeKey == scopeKey.Value
                        && e.IdempotencyKey == idempotencyKey.Value,
                    ct
                );

            if (existing is null)
            {
                throw;
            }

            var snapshot = MapToSnapshot(existing);

            if (existing.FingerprintHash != fingerprint.Hash)
            {
                return ReservationResult.FingerprintMismatch(snapshot);
            }

            if (existing.Status == ReceiptStatus.Completed)
            {
                return ReservationResult.Replay(snapshot);
            }

            return ReservationResult.InProgress(snapshot);
        }
    }

    public async Task CompleteAsync(
        Guid receiptId,
        CommandOutcome outcome,
        CapturedResource? primaryResource,
        CancellationToken ct
    )
    {
        var entity = await _dbContext
            .Set<ReceiptRecordEntity>()
            .FirstAsync(e => e.Id == receiptId, ct);

        entity.Status = ReceiptStatus.Completed;
        entity.OutcomePayload = outcome.Payload;
        entity.PrimaryResourceType = primaryResource?.Type;
        entity.PrimaryResourceId = primaryResource?.Id;
        entity.CompletedAt = _clock.UtcNow;
        entity.UpdatedAt = _clock.UtcNow;

        if (primaryResource is not null)
        {
            var consequence = new ReceiptConsequenceEntity
            {
                Id = Guid.NewGuid(),
                ReceiptId = receiptId,
                Kind = "CreatedResource",
                TypeName = primaryResource.Type,
                Resource = primaryResource.Id,
                Status = "Completed",
                CreatedAt = _clock.UtcNow,
                CompletedAt = _clock.UtcNow,
            };
            _dbContext.Set<ReceiptConsequenceEntity>().Add(consequence);
        }

        await _dbContext.SaveChangesAsync(ct);
    }

    public async Task<ReceiptSnapshot?> FindAsync(
        string operationName,
        ScopeKey scopeKey,
        IdempotencyKey idempotencyKey,
        CancellationToken ct
    )
    {
        var entity = await _dbContext
            .Set<ReceiptRecordEntity>()
            .FirstOrDefaultAsync(
                e =>
                    e.OperationName == operationName
                    && e.ScopeKey == scopeKey.Value
                    && e.IdempotencyKey == idempotencyKey.Value,
                ct
            );

        return entity is not null ? MapToSnapshot(entity) : null;
    }

    public Task<int> DeleteExpiredAsync(
        DateTimeOffset now,
        int batchSize = 500,
        CancellationToken ct = default
    ) => ReceiptRecordCleanup.DeleteExpiredAsync(_dbContext, now, batchSize, ct);

    private static ReceiptSnapshot MapToSnapshot(ReceiptRecordEntity entity)
    {
        return new ReceiptSnapshot(
            entity.Id,
            entity.OperationName,
            new ScopeKey(entity.ScopeKey),
            new IdempotencyKey(entity.IdempotencyKey),
            new RequestFingerprint(entity.FingerprintHash),
            entity.Status,
            entity.Status == ReceiptStatus.Completed
                ? new CommandOutcome(entity.OutcomePayload)
                : null,
            entity.PrimaryResourceType is not null
                ? new CapturedResource(entity.PrimaryResourceType, entity.PrimaryResourceId!)
                : null,
            entity.CreatedAt,
            entity.UpdatedAt,
            entity.CompletedAt,
            entity.ExpiresAt,
            entity.ErrorCode
        );
    }
}
