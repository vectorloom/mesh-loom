namespace Orders.Domain;

public class OrderLineItem
{
    public Guid Id { get; set; }

    public Guid OrderId { get; set; }

    public required Guid ProductId { get; set; }

    public required int Quantity { get; set; }

    public required decimal UnitPrice { get; set; }
}
