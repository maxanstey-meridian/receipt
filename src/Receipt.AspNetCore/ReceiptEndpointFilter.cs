using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;

namespace Receipt.AspNetCore;

public sealed class ReceiptEndpointFilter<TRequest>
{
    private readonly ReceiptOptions _options;

    public ReceiptEndpointFilter(ReceiptOptions options)
    {
        _options = options;
    }

    public async ValueTask<object?> InvokeAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next
    )
    {
        var httpContext = context.HttpContext;
        var services = httpContext.RequestServices;

        var keyValue = ExtractKey(httpContext);
        if (keyValue is null)
        {
            return ReceiptProblemDetails.KeyRequired();
        }

        var key = new IdempotencyKey(keyValue);
        var scope = ResolveScope(httpContext);
        var request = context.Arguments.OfType<TRequest>().FirstOrDefault();
        var hasher = services.GetRequiredService<IFingerprintHasher>();
        var fingerprint = FingerprintHelper.Compute(
            request,
            _options.FingerprintProjection,
            hasher
        );

        var dbContext = ResolveDbContext(services);
        object? handlerResult = null;
        EntityEntry? createdEntry = null;
        var createdResourceType = _options.CreatedResourceType;

        void CaptureCreatedEntry(object? sender, SavingChangesEventArgs args)
        {
            if (createdResourceType is null)
            {
                return;
            }

            var added = dbContext
                .ChangeTracker.Entries()
                .Where(e =>
                    e.Entity.GetType() == createdResourceType && e.State == EntityState.Added
                )
                .ToList();

            if (added.Count > 1)
            {
                throw new InvalidOperationException(
                    $"Declared ReplayCreatedResource<{createdResourceType.Name}> but multiple {createdResourceType.Name} entities were added."
                );
            }

            if (added.Count == 0)
            {
                return;
            }

            if (createdEntry is not null && !ReferenceEquals(createdEntry.Entity, added[0].Entity))
            {
                throw new InvalidOperationException(
                    $"Declared ReplayCreatedResource<{createdResourceType.Name}> but multiple {createdResourceType.Name} entities were added."
                );
            }

            createdEntry = added[0];
        }

        if (createdResourceType is not null)
        {
            dbContext.SavingChanges += CaptureCreatedEntry;
        }

        try
        {
            var runner = services.GetRequiredService<ReceiptRunner>();
            var outcome = await runner.ExecuteAsync(
                _options.OperationName!,
                key,
                scope,
                fingerprint,
                _options.ExpiresAfter!.Value,
                async () =>
                {
                    handlerResult = await next(context);

                    var statusCode = (handlerResult as IStatusCodeHttpResult)?.StatusCode ?? 200;
                    if (statusCode >= 400)
                    {
                        return new HandlerExecution(null, null);
                    }

                    if (createdResourceType is not null && createdEntry is not null)
                    {
                        var multiple = dbContext
                            .ChangeTracker.Entries()
                            .Any(e =>
                                e.Entity.GetType() == createdResourceType
                                && e.State == EntityState.Added
                            );
                        if (multiple)
                        {
                            throw new InvalidOperationException(
                                $"Declared ReplayCreatedResource<{createdResourceType.Name}> but multiple {createdResourceType.Name} entities were added."
                            );
                        }
                    }

                    CapturedResource? resource = null;
                    if (createdResourceType is not null)
                    {
                        if (createdEntry is null)
                        {
                            await dbContext.SaveChangesAsync(httpContext.RequestAborted);
                        }

                        if (createdEntry is null)
                        {
                            throw new InvalidOperationException(
                                $"Declared ReplayCreatedResource<{createdResourceType.Name}> but no {createdResourceType.Name} was added."
                            );
                        }

                        resource = ExtractPrimaryKey(createdEntry);
                    }

                    var payload = ReceiptResponseCapture.SerializeOutcome(handlerResult);
                    return new HandlerExecution(new CommandOutcome(payload), resource);
                },
                httpContext.RequestAborted
            );

            return outcome.Status switch
            {
                ReceiptOutcomeStatus.Executed => handlerResult,
                ReceiptOutcomeStatus.HandlerError => handlerResult,
                ReceiptOutcomeStatus.Replayed => ReceiptResponseCapture.BuildReplayResult(
                    outcome.Outcome!,
                    httpContext
                ),
                ReceiptOutcomeStatus.FingerprintMismatch =>
                    ReceiptProblemDetails.FingerprintMismatch(),
                ReceiptOutcomeStatus.InProgress => ReceiptProblemDetails.OperationInProgress(),
                _ => throw new InvalidOperationException(
                    $"Unexpected receipt outcome status: {outcome.Status}"
                ),
            };
        }
        finally
        {
            if (createdResourceType is not null)
            {
                dbContext.SavingChanges -= CaptureCreatedEntry;
            }
        }
    }

    private string? ExtractKey(HttpContext httpContext)
    {
        var headerName = _options.KeyHeaderName ?? "Idempotency-Key";
        if (!httpContext.Request.Headers.TryGetValue(headerName, out var values))
        {
            return null;
        }

        var value = values.FirstOrDefault();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private ScopeKey ResolveScope(HttpContext httpContext)
    {
        if (_options.ScopeResolver is null)
        {
            return ScopeKey.Global;
        }

        var scope = _options.ScopeResolver.Invoke(httpContext);
        return string.IsNullOrEmpty(scope) ? ScopeKey.Global : new ScopeKey(scope);
    }

    private DbContext ResolveDbContext(IServiceProvider services)
    {
        var dbContextType = _options.DbContextType;
        if (dbContextType is null)
        {
            throw new InvalidOperationException(
                "UseSameTransactionAs<TDbContext>() is required. Call it in the WithReceipt configuration."
            );
        }

        return (DbContext)services.GetRequiredService(dbContextType);
    }

    private static CapturedResource ExtractPrimaryKey(EntityEntry entry)
    {
        var resourceType = entry.Entity.GetType();
        var pk = entry.Metadata.FindPrimaryKey();
        if (pk is null)
        {
            throw new InvalidOperationException(
                $"Entity {resourceType.Name} has no primary key defined."
            );
        }

        var keyValue = pk
            .Properties.Select(p => entry.Property(p.Name).CurrentValue?.ToString())
            .FirstOrDefault();

        return new CapturedResource(resourceType.Name, keyValue ?? "unknown");
    }
}
