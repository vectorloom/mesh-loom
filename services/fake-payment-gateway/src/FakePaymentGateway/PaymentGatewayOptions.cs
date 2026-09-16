namespace FakePaymentGateway;

public class PaymentGatewayOptions
{
    public const string SectionName = "PaymentGateway";

    /// <summary>Approve everything under the hard decline threshold (see
    /// PaymentGatewayService) except this ~5% random slice — toggle off for demos where a
    /// predictable outcome matters more than realism.</summary>
    public bool RandomDeclinesEnabled { get; set; } = true;
}
