using MorphDB.Core.Models;
using MorphDB.Core.Pipeline;
using MorphDB.Core.Security;
using MorphDB.Npgsql.Infrastructure;
using MorphDB.Npgsql.Pipeline.Validators;
using Npgsql;

namespace MorphDB.Npgsql.Pipeline;

/// <summary>
/// Orchestrates the write pipeline, executing validators and transformers in order.
/// </summary>
public sealed class WritePipeline : IWritePipeline
{
    private readonly IEnumerable<IValidator> _validators;
    private readonly IEnumerable<ITransformer> _transformers;
    private readonly ISecurityContextAccessor _securityContextAccessor;
    private readonly IWriteExecutor _writeExecutor;
    private readonly PostgresUnitOfWorkFactory _units;

    // Statements sent in one round trip by a batch insert.
    private const int MaxQueuedStatements = 1000;

    public WritePipeline(
        IEnumerable<IValidator> validators,
        IEnumerable<ITransformer> transformers,
        ISecurityContextAccessor securityContextAccessor,
        IWriteExecutor writeExecutor,
        MorphConnectionFactory connections)
    {
        // Sort by Order for consistent execution
        _validators = validators.OrderBy(v => v.Order).ToList();
        _transformers = transformers.OrderBy(t => t.Order).ToList();
        _securityContextAccessor = securityContextAccessor;
        _writeExecutor = writeExecutor;
        _units = new PostgresUnitOfWorkFactory(connections);
    }

    public async Task<WriteResult> InsertAsync(
        Guid projectId,
        TableMetadata table,
        IDictionary<string, object?> data,
        WriteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var context = CreateContext(projectId, table, data, WriteOperationType.Insert, options, cancellationToken);
        return await ExecutePipelineAsync(context);
    }

    public async Task<IReadOnlyList<WriteResult>> InsertBatchAsync(
        Guid projectId,
        TableMetadata table,
        IReadOnlyList<IDictionary<string, object?>> records,
        WriteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        // Looking a unique value up before its row is written costs a statement and a round trip a row, and the unique
        // index answers the same question. So a batch is written first without asking. Only when that is refused is it
        // undone and run again row by row, which finds the row to name and says what is wrong with it.
        var asked = options ?? WriteOptions.Default;
        if (records.Count > 1 && asked.ValidateUnique && UniqueValidator.Applies(table))
        {
            try
            {
                var written = await _units.RunAsync(
                    () => InsertRowsAsync(projectId, table, records, asked with { ValidateUnique = false }, cancellationToken),
                    AllWritten,
                    cancellationToken);
                if (AllWritten(written))
                    return written;
            }
            catch (Exception refused) when (refused is MorphDB.Core.Exceptions.MorphDbException or PostgresException { SqlState: ['2', '2' or '3', ..] })
            {
                // Told apart, and answered, by the run below.
            }
        }

        return await InsertRowsAsync(projectId, table, records, asked, cancellationToken);
    }

    private static bool AllWritten(IReadOnlyList<WriteResult> results) => results.Count == 0 || results[^1].Success;

    /// <summary>
    /// Each row runs the whole pipeline in order, as a single insert would; only the statements are queued and sent
    /// together. A step that reads stored rows first sends the queue, so it sees every earlier row of the batch — the
    /// batch means exactly what the same inserts one by one do. The first row that fails ends it, as the last result.
    /// </summary>
    private async Task<IReadOnlyList<WriteResult>> InsertRowsAsync(
        Guid projectId,
        TableMetadata table,
        IReadOnlyList<IDictionary<string, object?>> records,
        WriteOptions options,
        CancellationToken cancellationToken)
    {
        var results = new List<WriteResult>(records.Count);
        var queued = new List<IWriteContext>(Math.Min(records.Count, MaxQueuedStatements));

        async Task SendQueuedAsync()
        {
            if (queued.Count == 0)
                return;
            results.AddRange(await _writeExecutor.ExecuteInsertBatchAsync(queued, results.Count));
            queued.Clear();
        }

        foreach (var record in records)
        {
            var context = CreateContext(projectId, table, record, WriteOperationType.Insert, options, cancellationToken);
            if (await PrepareAsync(context, SendQueuedAsync) is { } failed)
            {
                await SendQueuedAsync();
                results.Add(failed);
                return results;
            }

            queued.Add(context);
            if (queued.Count == MaxQueuedStatements)
                await SendQueuedAsync();
        }

        await SendQueuedAsync();
        return results;
    }

    public async Task<WriteResult> UpdateAsync(
        Guid projectId,
        TableMetadata table,
        Guid recordId,
        IDictionary<string, object?> data,
        IDictionary<string, object?>? existingData = null,
        WriteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var context = CreateContext(projectId, table, data, WriteOperationType.Update, options, cancellationToken, recordId, existingData);
        return await ExecutePipelineAsync(context);
    }

    public async Task<WriteResult> UpsertAsync(
        Guid projectId,
        TableMetadata table,
        IDictionary<string, object?> data,
        IReadOnlyList<string>? keyColumns = null,
        WriteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var context = CreateContext(projectId, table, data, WriteOperationType.Upsert, options, cancellationToken, keyColumns: keyColumns);
        return await ExecutePipelineAsync(context);
    }

    public async Task<WriteResult> DeleteAsync(
        Guid projectId,
        TableMetadata table,
        Guid recordId,
        IDictionary<string, object?>? existingData = null,
        WriteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var context = CreateContext(projectId, table, new Dictionary<string, object?>(), WriteOperationType.Delete, options, cancellationToken, recordId, existingData);

        // For delete, we only run transformers (soft delete) and skip validators
        foreach (var transformer in _transformers)
        {
            if (!context.ShouldContinue)
                break;
            if (transformer.ShouldExecute(context))
            {
                await transformer.ExecuteAsync(context);
            }
        }

        if (context.Errors.Count > 0)
        {
            return WriteResult.Failed(context.Errors.ToArray());
        }

        return await _writeExecutor.ExecuteDeleteAsync(context);
    }

    public async Task<WriteResult> ValidateAsync(
        Guid projectId,
        TableMetadata table,
        IDictionary<string, object?> data,
        WriteOperationType operationType,
        WriteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var context = CreateContext(projectId, table, data, operationType, options, cancellationToken);

        // Run transformers first (to apply defaults, etc.)
        foreach (var transformer in _transformers)
        {
            if (!context.ShouldContinue)
                break;
            if (transformer.ShouldExecute(context))
            {
                await transformer.ExecuteAsync(context);
            }
        }

        // Then run validators
        foreach (var validator in _validators)
        {
            if (!context.ShouldContinue)
                break;
            if (validator.ShouldExecute(context))
            {
                await validator.ExecuteAsync(context);
            }
        }

        if (context.Errors.Count > 0)
        {
            return WriteResult.Failed(context.Errors.ToArray());
        }

        // Don't actually write, just return the transformed data
        return WriteResult.Ok(context.Data);
    }

    public async Task<IReadOnlyList<WriteResult>> ValidateBatchAsync(
        Guid projectId,
        TableMetadata table,
        IReadOnlyList<IDictionary<string, object?>> records,
        WriteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var results = new List<WriteResult>(records.Count);

        foreach (var record in records)
        {
            if (cancellationToken.IsCancellationRequested)
                break;
            var result = await ValidateAsync(projectId, table, record, WriteOperationType.Insert, options, cancellationToken);
            results.Add(result);
        }

        return results;
    }

    private async Task<WriteResult> ExecutePipelineAsync(WriteContext context)
    {
        if (await PrepareAsync(context) is { } failed)
            return failed;

        var split = context.Options.ValidateCheck && context.OperationType is WriteOperationType.Update or WriteOperationType.Upsert
            ? CheckValidator.SplitChecks(context.Table, context.Data)
            : [];
        if (split.Count == 0)
            return await _writeExecutor.ExecuteAsync(context);

        // Judged on the row the statement returned, and undone when it breaks one.
        return await _units.RunAsync(
            async () =>
            {
                var written = await _writeExecutor.ExecuteAsync(context);
                if (!written.Success || written.Data is null)
                    return written;

                foreach (var violation in CheckValidator.Violations(context.Table, split, context.Data, written.Data))
                {
                    context.AddError(violation.Field, ValidationErrorCodes.CheckViolation, violation.Message, violation.Value);
                }

                return context.Errors.Count > 0 ? WriteResult.Failed(context.Errors.ToArray()) : written;
            },
            result => result.Success,
            context.CancellationToken);
    }

    /// <summary>
    /// Runs the transformers, then the validators. Returns the failure that ends the write, or null when
    /// the context is ready for the executor. <paramref name="beforeReadingStoredRows"/> runs ahead of
    /// any step that reads stored rows — a batch sends what it has queued there.
    /// </summary>
    private async Task<WriteResult?> PrepareAsync(WriteContext context, Func<Task>? beforeReadingStoredRows = null)
    {
        // Phase 1: Run transformers (apply defaults, timestamps, etc.)
        foreach (var transformer in _transformers)
        {
            if (!context.ShouldContinue)
                break;
            await RunStepAsync(transformer, context, beforeReadingStoredRows);
        }

        if (!context.ShouldContinue || context.Errors.Count > 0)
        {
            return WriteResult.Failed(context.Errors.ToArray());
        }

        // Phase 2: Run validators
        foreach (var validator in _validators)
        {
            if (!context.ShouldContinue)
                break;
            await RunStepAsync(validator, context, beforeReadingStoredRows);
        }

        if (context.Errors.Count > 0)
        {
            return WriteResult.Failed(context.Errors.ToArray());
        }

        return null;
    }

    private static async Task RunStepAsync(IWritePipelineStep step, WriteContext context, Func<Task>? beforeReadingStoredRows)
    {
        if (!step.ShouldExecute(context))
            return;
        if (beforeReadingStoredRows is not null && step.ReadsStoredRows(context))
            await beforeReadingStoredRows();
        await step.ExecuteAsync(context);
    }

    private WriteContext CreateContext(
        Guid projectId,
        TableMetadata table,
        IDictionary<string, object?> data,
        WriteOperationType operationType,
        WriteOptions? options,
        CancellationToken cancellationToken,
        Guid? recordId = null,
        IDictionary<string, object?>? existingData = null,
        IReadOnlyList<string>? keyColumns = null)
    {
        return new WriteContext
        {
            ProjectId = projectId,
            Table = table,
            OperationType = operationType,
            RecordId = recordId,
            Data = new Dictionary<string, object?>(data),
            OriginalData = new Dictionary<string, object?>(data),
            ExistingData = existingData,
            KeyColumns = keyColumns,
            Options = options ?? WriteOptions.Default,
            SecurityContext = _securityContextAccessor.ContextOrNull,
            CancellationToken = cancellationToken
        };
    }
}

/// <summary>
/// Executes the actual database write after pipeline validation.
/// </summary>
public interface IWriteExecutor
{
    Task<WriteResult> ExecuteAsync(IWriteContext context);
    Task<WriteResult> ExecuteDeleteAsync(IWriteContext context);

    /// <summary>
    /// Inserts prepared rows of one table in a single round trip, results in input order.
    /// <paramref name="firstIndex"/> is the position of the first of them in the caller's batch, by which
    /// a refused row is named.
    /// </summary>
    Task<IReadOnlyList<WriteResult>> ExecuteInsertBatchAsync(IReadOnlyList<IWriteContext> contexts, int firstIndex = 0);
}
