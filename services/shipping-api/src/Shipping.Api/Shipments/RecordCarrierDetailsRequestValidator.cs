using FluentValidation;
using Shipping.Contracts;
using Shipping.Domain;

namespace Shipping.Api.Shipments;

public class RecordCarrierDetailsRequestValidator : AbstractValidator<RecordCarrierDetailsRequest>
{
    public RecordCarrierDetailsRequestValidator()
    {
        RuleFor(x => x.TrackingNumber).NotEmpty().MaximumLength(Shipment.TrackingNumberMaxLength);
        RuleFor(x => x.EstimatedDeliveryDate).NotEqual(default(DateOnly));
    }
}
