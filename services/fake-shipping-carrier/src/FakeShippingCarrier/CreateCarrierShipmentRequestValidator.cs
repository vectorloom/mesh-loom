using FakeShippingCarrier.Contracts;
using FluentValidation;

namespace FakeShippingCarrier;

public class CreateCarrierShipmentRequestValidator : AbstractValidator<CreateCarrierShipmentRequest>
{
    public CreateCarrierShipmentRequestValidator()
    {
        RuleFor(x => x.ShipmentId).NotEmpty();
        RuleFor(x => x.RecipientName).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Address).NotEmpty().MaximumLength(500);
    }
}
