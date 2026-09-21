using FluentValidation;

namespace Orders.Api.Orders;

/// <summary>
/// Registered for CreateOrderCommand (the MediatR pipeline behavior validates the command that
/// flows through the pipeline), but its rules operate on the wrapped Orders.Contracts request
/// DTO per docs/build-instructions.md ("FluentValidation validator for CreateOrderCommand
/// (operating on the Orders.Contracts request DTO)").
/// </summary>
public class CreateOrderCommandValidator : AbstractValidator<CreateOrderCommand>
{
    public CreateOrderCommandValidator()
    {
        RuleFor(c => c.Request.CustomerId).NotEmpty();

        RuleFor(c => c.Request.Items)
            .NotEmpty()
            .WithMessage("An order must contain at least one line item.");

        RuleForEach(c => c.Request.Items).ChildRules(item =>
        {
            item.RuleFor(i => i.ProductId).NotEmpty();
            item.RuleFor(i => i.Quantity).GreaterThan(0);
            item.RuleFor(i => i.UnitPrice).GreaterThan(0);
        });
    }
}
