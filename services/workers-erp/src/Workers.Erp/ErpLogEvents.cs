namespace Workers.Erp;

/// <summary>Stable EventIds for Workers.Erp (4110-4119; the workers use 4001-4199), so Seq
/// queries can match on the name.</summary>
public static class ErpLogEvents
{
    /// <summary>The ERP stored the order's record.</summary>
    public static readonly EventId OrderRecordedInErp = new(4110, nameof(OrderRecordedInErp));

    /// <summary>The ERP already held the same record (a redelivered or resubmitted command).</summary>
    public static readonly EventId OrderAlreadyInErp = new(4111, nameof(OrderAlreadyInErp));
}
