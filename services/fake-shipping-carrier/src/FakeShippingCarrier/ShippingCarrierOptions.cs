namespace FakeShippingCarrier;

public class ShippingCarrierOptions
{
    public const string SectionName = "ShippingCarrier";

    /// <summary>
    /// Fault injection for demos and the saga's end-to-end check (Milestone 4): when true, every
    /// booking is rejected with 422, the way a real carrier refuses an undeliverable address, so
    /// the shipping step fails and the saga compensates (refund + release). Off by default; set
    /// ShippingCarrier__RejectAllShipments=true on the container to turn it on. A rejection is not
    /// remembered under its Idempotency-Key, so turning the switch off lets a retry book normally.
    /// </summary>
    public bool RejectAllShipments { get; set; }
}
