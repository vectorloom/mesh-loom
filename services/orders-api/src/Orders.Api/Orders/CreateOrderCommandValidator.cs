using FluentValidation;

namespace Orders.Api.Orders;

/// <summary>
/// Registered for CreateOrderCommand (the MediatR pipeline behavior validates the command that
/// flows through the pipeline), but its rules operate on the wrapped Orders.Contracts request
/// DTO per docs/build-instructions.md ("FluentValidation validator for CreateOrderCommand
/// (operating on the Orders.Contracts request DTO)"). Max lengths match the column sizes in
/// OrdersDbContext.
/// </summary>
public class CreateOrderCommandValidator : AbstractValidator<CreateOrderCommand>
{
    public const int PaymentMethodTokenMaxLength = 64;
    public const int RecipientNameMaxLength = 200;
    public const int ShippingAddressMaxLength = 500;

    /// <summary>Milestone 6b: the most lines one order may have (a payload cap, and what one
    /// Inventory.Api batch read can price: at most ProductBatch.MaxIds products).</summary>
    public const int MaxLineItems = 50;

    public CreateOrderCommandValidator()
    {
        RuleFor(c => c.Request.CustomerId).NotEmpty();

        RuleFor(c => c.Request.Items)
            .NotEmpty()
            .WithMessage("An order must contain at least one line item.")
            .Must(items => items is null || items.Count <= MaxLineItems)
            .WithMessage($"An order can have at most {MaxLineItems} line items.");

        RuleForEach(c => c.Request.Items).ChildRules(item =>
        {
            item.RuleFor(i => i.ProductId).NotEmpty();
            item.RuleFor(i => i.Quantity).GreaterThan(0);
            item.RuleFor(i => i.UnitPrice).GreaterThan(0);
        });

        // Milestone 6b: an Idempotency-Key header, when sent, must be a usable key (1-64 of
        // A-Z a-z 0-9 - _ . :). Absent is fine; present but empty or malformed is a 400.
        RuleFor(c => c.IdempotencyKey)
            .Must(key => key is null || Idempotency.IdempotencyOptions.IsValidKey(key))
            .WithName(Idempotency.IdempotencyOptions.HeaderName)
            .OverridePropertyName(Idempotency.IdempotencyOptions.HeaderName)
            .WithMessage($"The {Idempotency.IdempotencyOptions.HeaderName} header must be {Idempotency.IdempotencyOptions.Rule}");

        RuleFor(c => c.Request.PaymentMethodToken)
            .NotEmpty()
            .MaximumLength(PaymentMethodTokenMaxLength);

        RuleFor(c => c.Request.Shipping)
            .NotNull()
            .ChildRules(shipping =>
            {
                shipping.RuleFor(s => s.RecipientName).NotEmpty().MaximumLength(RecipientNameMaxLength);
                shipping.RuleFor(s => s.Address).NotEmpty().MaximumLength(ShippingAddressMaxLength);
            });
    }
}
