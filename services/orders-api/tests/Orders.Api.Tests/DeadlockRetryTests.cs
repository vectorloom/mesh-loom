using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Azure.Messaging.ServiceBus;
using BuildingBlocks.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orders.Contracts;
using Orders.Domain;
using Orders.Infrastructure;

namespace Orders.Api.Tests;

/// <summary>
/// Milestone 7c (ADR 0031): real deadlocks on the Testcontainers SQL Server, and the app's
/// deadlock-only execution strategy running the victim again. Each deadlock is forced, not hoped
/// for: both sides take their first lock before either asks for its second.
/// <para>
/// The tests' own SQL (a two-row lock table and the statements that lock it) is test code, on a
/// connection of its own; the app's code stays EF Core only.
/// </para>
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class DeadlockRetryTests(OrdersApiFixture fixture)
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Two transactions on the app's own OrdersDbContext (each run, as the app requires, inside its
    /// execution strategy) update two orders in opposite order. SQL Server picks one as the
    /// deadlock victim and rolls it back; the strategy runs the victim's whole transaction again,
    /// and it commits. Each side appends its name to both orders, so each write must show exactly
    /// once: the survivor's first, then the victim's.
    /// <para>
    /// The victim's second attempt waits until the survivor has committed. Without that, the
    /// strategy's immediate retry can read an order just before the survivor updates it, and then
    /// fails on a stale RowVersion: a concurrency conflict, which the strategy rightly doesn't
    /// retry, and not what this test is about.
    /// </para>
    /// </summary>
    [Fact]
    public async Task TwoAppTransactions_LockingTwoOrdersInOppositeOrder_TheDeadlockVictimSucceedsOnRetry()
    {
        var first = await SeedOrderAsync();
        var second = await SeedOrderAsync();
        var xLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var yLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var xFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var yFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var x = Task.Run(() => UpdateBothAsync("x", first, second, xLocked, yLocked.Task, xFinished, yFinished.Task));
        var y = Task.Run(() => UpdateBothAsync("y", second, first, yLocked, xLocked.Task, yFinished, xFinished.Task));
        var sides = await Task.WhenAll(x, y).WaitAsync(StepTimeout);

        // Exactly one side was the victim: its first attempt failed with a real 1205 and the
        // strategy ran it a second time; neither side surfaced an error.
        Assert.Equal([1, 2], sides.Select(s => s.Attempts).Order());
        var failures = sides.SelectMany(s => s.Failures).ToList();
        Assert.True(DeadlockRetryingExecutionStrategy.IsDeadlock(Assert.Single(failures)));
        var survivorThenVictim = sides[0].Attempts == 2 ? "yx" : "xy";
        var names = await fixture.WithDbContextAsync(db => db.Orders.AsNoTracking()
            .Where(o => o.Id == first || o.Id == second)
            .Select(o => o.RecipientName)
            .ToListAsync());
        Assert.Equal([survivorThenVictim, survivorThenVictim], names);
    }

    /// <summary>
    /// POST /v1/orders writes the order, the Event Grid outbox row and MassTransit's outbox rows in
    /// one SaveChanges. Here that transaction is made a deadlock victim (1205) on its first attempt:
    /// just before its INSERT batch, it locks row 1 of a lock table and then waits for row 2, which
    /// this test holds while it waits for row 1, at a higher deadlock priority. The strategy runs
    /// the SaveChanges again and the partner gets a 201: exactly one order, one Event Grid row, and
    /// one OrderPlaced on order-placed-trigger (MassTransit's bus outbox delivered its row, under
    /// the same strategy).
    /// </summary>
    [Fact]
    public async Task CreateOrder_UnderAForcedDeadlock_PlacesExactlyOneOrder_WithBothOutboxRows()
    {
        await EnsureLockTableAsync();
        var customer = $"deadlock-{Guid.NewGuid():N}";
        var request = new CreateOrderRequest(customer, [fixture.Inventory.Line(12m, 2)], TestOrderData.PaymentMethodToken, TestOrderData.Shipping);
        var client = await fixture.CreateAuthorizedClientAsync();
        var failuresBefore = DeadlocksRecorded("INSERT INTO [Orders]");
        var appHoldsRow1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var test = await OpenTestConnectionAsync();
        await using var testTransaction = (SqlTransaction)await test.BeginTransactionAsync();
        await ExecuteAsync(test, testTransaction, "SET DEADLOCK_PRIORITY HIGH; UPDATE dbo.DeadlockProbe SET Touched = Touched + 1 WHERE Id = 2;");

        fixture.SqlCommands.BeforeNextCommand(
            command => command.CommandText.Contains("INSERT INTO [Orders]", StringComparison.Ordinal)
                && command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, customer)),
            async (command, cancellationToken) =>
            {
                // On the app's own connection, inside the SaveChanges transaction.
                await using var probe = command.Connection!.CreateCommand();
                probe.Transaction = command.Transaction;
                probe.CommandText = "UPDATE dbo.DeadlockProbe SET Touched = Touched + 1 WHERE Id = 1;";
                await probe.ExecuteNonQueryAsync(cancellationToken);
                appHoldsRow1.TrySetResult();
                probe.CommandText = "UPDATE dbo.DeadlockProbe SET Touched = Touched + 1 WHERE Id = 2;";
                await probe.ExecuteNonQueryAsync(cancellationToken); // blocks on this test: 1205
            });
        HttpResponseMessage response;
        try
        {
            var post = client.PostAsJsonAsync("/v1/orders", request);
            await appHoldsRow1.Task.WaitAsync(StepTimeout);
            // Waits for the app's row 1, closing the cycle; SQL Server rolls the app back instead.
            await ExecuteAsync(test, testTransaction, "UPDATE dbo.DeadlockProbe SET Touched = Touched + 1 WHERE Id = 1;");
            await testTransaction.CommitAsync();
            response = await post.WaitAsync(StepTimeout);
        }
        finally
        {
            fixture.SqlCommands.Disarm();
        }

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<OrderResponse>();
        Assert.Equal(1, DeadlocksRecorded("INSERT INTO [Orders]") - failuresBefore);
        Assert.Equal(created!.OrderId, Assert.Single(await fixture.WithDbContextAsync(db =>
            db.Orders.Where(o => o.CustomerId == customer).Select(o => o.Id).ToListAsync())));
        var id = created.OrderId.ToString();
        Assert.Equal(1, await fixture.WithDbContextAsync(db => db.EventGridOutboxMessages.CountAsync(m => m.PayloadJson.Contains(id))));
        Assert.Equal(1, await CountOrderPlacedAsync(id));
    }

    /// <summary>One side of the opposite-order pair: its first row, then (on the first attempt)
    /// wait until the other side holds its own first row, then its second row. A second attempt
    /// (the deadlock victim's) starts only once the other side has finished. Returns how many
    /// times the strategy ran it and what each failed attempt threw (the deadlock may surface on
    /// the read of the second row, while its reader is iterated, so it is caught here rather than
    /// by a command interceptor).</summary>
    private async Task<(int Attempts, List<Exception> Failures)> UpdateBothAsync(string name, Guid firstId, Guid secondId, TaskCompletionSource locked, Task otherLocked, TaskCompletionSource finished, Task otherFinished)
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
        var attempts = 0;
        var failures = new List<Exception>();
        try
        {
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                attempts++;
                db.ChangeTracker.Clear();
                if (attempts > 1)
                {
                    await otherFinished.WaitAsync(StepTimeout);
                }

                try
                {
                    await using var transaction = await db.Database.BeginTransactionAsync();

                    (await db.Orders.SingleAsync(o => o.Id == firstId)).RecipientName += name;
                    await db.SaveChangesAsync();
                    if (attempts == 1)
                    {
                        locked.TrySetResult();
                        await otherLocked.WaitAsync(StepTimeout);
                    }

                    (await db.Orders.SingleAsync(o => o.Id == secondId)).RecipientName += name;
                    await db.SaveChangesAsync();
                    await transaction.CommitAsync();
                }
                catch (Exception exception)
                {
                    failures.Add(exception);
                    throw;
                }
            });
        }
        finally
        {
            // Also when this side failed, so that its error surfaces and not the other's timeout.
            finished.TrySetResult();
        }

        return (attempts, failures);
    }

    private async Task<Guid> SeedOrderAsync()
    {
        var orderId = Guid.NewGuid();
        await fixture.WithDbContextAsync(async db =>
        {
            db.Orders.Add(new Order { Id = orderId, CustomerId = "deadlock-test-customer", Status = OrderStatus.Pending, CreatedAt = DateTimeOffset.UtcNow });
            return await db.SaveChangesAsync();
        });
        return orderId;
    }

    /// <summary>App commands (by a fragment of their text) that failed as a deadlock victim, so
    /// far; a background service's deadlock elsewhere can't change the count.</summary>
    private int DeadlocksRecorded(string commandFragment) =>
        fixture.SqlCommands.Failures.Count(f => f.Number == 1205 && f.CommandText.Contains(commandFragment, StringComparison.Ordinal));

    /// <summary>Every OrderPlaced for the order on order-placed-trigger: the first within 30 s, then
    /// any duplicate within 5 s more.</summary>
    private async Task<int> CountOrderPlacedAsync(string orderId)
    {
        await using var client = new ServiceBusClient(fixture.ServiceBusConnectionString);
        await using var receiver = client.CreateReceiver("order-placed-trigger");
        var count = 0;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var message = await receiver.ReceiveMessageAsync(deadline - DateTime.UtcNow);
            if (message is null)
            {
                break;
            }

            await receiver.CompleteMessageAsync(message);
            if (message.Body.ToString().Contains(orderId, StringComparison.Ordinal) && ++count == 1)
            {
                deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            }
        }

        return count;
    }

    private async Task EnsureLockTableAsync()
    {
        await using var connection = await OpenTestConnectionAsync();
        await ExecuteAsync(connection, null, """
            IF OBJECT_ID(N'dbo.DeadlockProbe') IS NULL
                CREATE TABLE dbo.DeadlockProbe (Id int NOT NULL PRIMARY KEY, Touched int NOT NULL);
            IF NOT EXISTS (SELECT 1 FROM dbo.DeadlockProbe)
                INSERT INTO dbo.DeadlockProbe (Id, Touched) VALUES (1, 0), (2, 0);
            """);
    }

    /// <summary>Unpooled, so its SET DEADLOCK_PRIORITY can't follow a pooled connection back into
    /// anything else.</summary>
    private async Task<SqlConnection> OpenTestConnectionAsync()
    {
        var connection = new SqlConnection(new SqlConnectionStringBuilder(fixture.OrdersDbConnectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task ExecuteAsync(SqlConnection connection, SqlTransaction? transaction, string sql)
    {
        await using var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = 60 };
        await command.ExecuteNonQueryAsync();
    }
}
