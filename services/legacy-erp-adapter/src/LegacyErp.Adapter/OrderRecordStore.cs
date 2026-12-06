using System.Collections.Concurrent;
using System.Text.Json;
using LegacyErp.Contracts;

namespace LegacyErp.Adapter;

/// <summary>What <see cref="OrderRecordStore.SubmitAsync"/> did with a record.</summary>
public enum SubmitOutcome
{
    /// <summary>New ORDR_ID: appended to the file.</summary>
    Stored,

    /// <summary>The same record was already stored under its ORDR_ID: nothing appended.</summary>
    Replayed,

    /// <summary>A different record is stored under the ORDR_ID: refused, nothing appended.</summary>
    Conflict,
}

/// <param name="Stored">The record the ERP holds under the ORDR_ID after the call.</param>
public sealed record SubmitResult(SubmitOutcome Outcome, SubmitOrderRecordRequest Stored);

/// <summary>
/// Stands in for "the legacy system's own persistence," which we don't own or model:
/// docs/build-instructions.md explicitly leaves this as "a simple EF Core table or even a
/// flat file, your call" since this service intentionally has no rich domain model. A
/// JSON-lines file keeps the adapter genuinely thin: no database, no migrations.
/// <para>
/// Idempotent by ORDR_ID since Milestone 7b. An index of the stored records, keyed by ORDR_ID, is
/// loaded from the file when the store is created (so it survives a restart) and kept up to date
/// by every append. A submission checks the index and appends under one lock, so concurrent
/// submissions for the same ORDR_ID resolve to one line: the first is stored, an identical one is
/// replayed, a different one is a conflict. The ERP never overwrites a record.
/// </para>
/// </summary>
public class OrderRecordStore
{
    private readonly string _filePath;
    private readonly ILogger<OrderRecordStore> _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, SubmitOrderRecordRequest> _index = new(StringComparer.Ordinal);

    public OrderRecordStore(IConfiguration configuration, ILogger<OrderRecordStore> logger)
    {
        _filePath = configuration["OrderRecordStore:FilePath"] ?? "data/legacy-order-records.jsonl";
        _logger = logger;
        LoadIndex();
    }

    public SubmitOrderRecordRequest? Find(string orderId) => _index.GetValueOrDefault(orderId);

    public async Task<SubmitResult> SubmitAsync(SubmitOrderRecordRequest record, CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            if (_index.TryGetValue(record.ORDR_ID, out var stored))
            {
                return new SubmitResult(stored == record ? SubmitOutcome.Replayed : SubmitOutcome.Conflict, stored);
            }

            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // Not cancellable once started: a half-written line would be worse than a late one.
            await File.AppendAllTextAsync(_filePath, JsonSerializer.Serialize(record) + Environment.NewLine, CancellationToken.None);
            _index[record.ORDR_ID] = record;
            return new SubmitResult(SubmitOutcome.Stored, record);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Rebuilds the index from the file. A line that doesn't parse (a torn last line after a crash)
    /// is skipped with a warning. If the file holds several records for one ORDR_ID (it was
    /// append-only before Milestone 7b), the first is the one the ERP keeps.
    /// </summary>
    private void LoadIndex()
    {
        if (!File.Exists(_filePath))
        {
            return;
        }

        var lineNumber = 0;
        foreach (var line in File.ReadLines(_filePath))
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            SubmitOrderRecordRequest? record;
            try
            {
                record = JsonSerializer.Deserialize<SubmitOrderRecordRequest>(line);
            }
            catch (JsonException)
            {
                record = null;
            }

            if (record?.ORDR_ID is not { Length: > 0 })
            {
                _logger.LogWarning("Skipped unreadable line {LineNumber} of {FilePath}.", lineNumber, _filePath);
                continue;
            }

            if (!_index.TryAdd(record.ORDR_ID, record))
            {
                _logger.LogWarning("Line {LineNumber} repeats ORDR_ID {OrderRecordId}; keeping the first record.", lineNumber, record.ORDR_ID);
            }
        }

        _logger.LogInformation("Loaded {RecordCount} order record(s) from {FilePath}.", _index.Count, _filePath);
    }
}
