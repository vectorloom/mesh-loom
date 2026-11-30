using System.Net;
using System.Net.Http.Json;
using BuildingBlocks.Messaging.Workers;
using LegacyErp.Contracts;

namespace Workers.Erp.Clients;

/// <summary>
/// Typed client for LegacyErp.Adapter: base URL from LegacyErp:BaseUrl, X-Internal-Api-Key and the
/// standard resilience pipeline from <see cref="DownstreamHttpExtensions.AddDownstreamApiClient{TClient}"/>.
/// </summary>
public sealed class LegacyErpClient(HttpClient http)
{
    /// <summary>
    /// POST /erp/SubmitOrderRecord. Idempotent by ORDR_ID: a 200 is the record stored now or the
    /// same record replayed (<see cref="SubmitOrderRecordResponse.RCPT_CD"/>), and either one is
    /// done. A 409 means the ERP holds a <em>different</em> record under the ORDR_ID: our mapping
    /// changed or the data diverged, and retrying can't fix it, so it is
    /// <see cref="NonTransientDownstreamException"/> here. (The shared
    /// <see cref="DownstreamResponse.ThrowIfFailed"/> treats a 409 as transient, because Inventory.Api's
    /// 409 is a concurrency conflict worth retrying; the ERP's isn't.) Any other 4xx is
    /// non-transient too; 5xx, 408 and 429 are retried.
    /// </summary>
    public async Task<SubmitOrderRecordResponse> SubmitAsync(SubmitOrderRecordRequest record, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsJsonAsync("erp/SubmitOrderRecord", record, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            throw new NonTransientDownstreamException(
                $"LegacyErp.Adapter POST /erp/SubmitOrderRecord refused ORDR_ID {record.ORDR_ID} with 409 Conflict: it holds a different record for the order.",
                response.StatusCode);
        }

        DownstreamResponse.ThrowIfFailed(response, "LegacyErp.Adapter POST /erp/SubmitOrderRecord");

        return await response.Content.ReadFromJsonAsync<SubmitOrderRecordResponse>(cancellationToken)
            ?? throw new NonTransientDownstreamException("LegacyErp.Adapter returned an empty receipt.", response.StatusCode);
    }
}
