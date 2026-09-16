using System.Text.Json;
using LegacyErp.Contracts;

namespace LegacyErp.Adapter;

/// <summary>
/// Stands in for "the legacy system's own persistence," which we don't own or model —
/// docs/build-instructions.md explicitly leaves this as "a simple EF Core table or even a
/// flat file, your call" since this service intentionally has no rich domain model. A
/// JSON-lines file keeps the adapter genuinely thin: no database, no migrations, nothing
/// beyond "prove the record was received and durably stored somewhere."
/// </summary>
public class OrderRecordStore(IConfiguration configuration)
{
    private readonly string _filePath = configuration["OrderRecordStore:FilePath"] ?? "data/legacy-order-records.jsonl";
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public async Task AppendAsync(SubmitOrderRecordRequest record, CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var line = JsonSerializer.Serialize(record) + Environment.NewLine;

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await File.AppendAllTextAsync(_filePath, line, cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
