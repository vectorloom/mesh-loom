using FakePaymentGateway.Contracts;
using FluentValidation;

namespace FakePaymentGateway;

public class ChargeRequestValidator : AbstractValidator<ChargeRequest>
{
    public ChargeRequestValidator()
    {
        RuleFor(x => x.OrderId).NotEmpty();
        RuleFor(x => x.Amount).GreaterThan(0);
        RuleFor(x => x.CardToken).NotEmpty();
    }
}
