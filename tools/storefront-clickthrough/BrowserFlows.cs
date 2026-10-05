#:property PublishAot=false
// Drives a real (headless) Microsoft Edge over the DevTools protocol through the Storefront's UI:
// pages load, the Vue apps run, and the script types into fields and clicks buttons in the page,
// the way a person would. Three flows plus the field errors (docs/architecture.md section 10,
// "Milestone 5 end-to-end check"); screenshots go to ./out. Not part of build-all.sh.
//   dotnet run BrowserFlows.cs          (from this folder, with the compose stack up)
// MESHLOOM_EDGE_PATH overrides the Edge executable, MESHLOOM_STOREFRONT_URL and
// MESHLOOM_INVENTORY_URL the published compose ports.
using System.Diagnostics;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

var store = Environment.GetEnvironmentVariable("MESHLOOM_STOREFRONT_URL") ?? "http://localhost:5112";
var inventoryUrl = Environment.GetEnvironmentVariable("MESHLOOM_INVENTORY_URL") ?? "http://localhost:5101";
var outDir = Path.Combine(AppContext.GetData("EntryPointFileDirectoryPath") as string ?? Directory.GetCurrentDirectory(), "out");
Directory.CreateDirectory(outDir);
var edgePath = Environment.GetEnvironmentVariable("MESHLOOM_EDGE_PATH") ?? @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
var profile = Path.Combine(Path.GetTempPath(), $"meshloom-edge-{Guid.NewGuid():N}");

using var edge = Process.Start(new ProcessStartInfo(edgePath,
    $"--headless=new --disable-gpu --remote-debugging-port=9333 --user-data-dir=\"{profile}\" --window-size=1280,1600 about:blank") { UseShellExecute = false })!;
try
{
    using var http = new HttpClient();
    JsonArray? targets = null;
    for (var i = 0; i < 40 && targets is null; i++)
    {
        try { targets = (await http.GetFromJsonAsync<JsonArray>("http://127.0.0.1:9333/json/list"))!; }
        catch { await Task.Delay(500); }
    }

    var wsUrl = (targets ?? throw new InvalidOperationException("Edge did not open its DevTools port.")).First(t => t!["type"]!.GetValue<string>() == "page")!["webSocketDebuggerUrl"]!.GetValue<string>();
    var page = await Cdp.ConnectAsync(wsUrl);

    var stock = await StockAsync(http, inventoryUrl);

    // Flow 1: register, browse, add to cart, checkout, watch the status page reach Completed.
    var email1 = $"browser-{Guid.NewGuid():N}@example.test";
    await page.GoAsync($"{store}/Account/Register");
    await page.FillAsync("#Email", email1);
    await page.FillAsync("#Password", "passw0rd1");
    await page.FillAsync("#ConfirmPassword", "passw0rd1");
    await page.ClickAndNavigateAsync("form button[type=submit]");
    Log($"Flow 1: registered {email1}; nav shows: {await page.TextAsync(".navbar-text")}");

    var cheap = stock.Last(p => p.Price <= 100m && p.Stock >= 5);
    await page.GoAsync($"{store}/?category={Uri.EscapeDataString(cheap.Category)}");
    await page.WaitForAsync("document.querySelectorAll('.product-card').length > 0");
    Log($"Flow 1: browsing '{cheap.Category}': {await page.EvalAsync("document.querySelectorAll('.product-card').length")} product cards rendered");
    await page.AddToCartAsync(cheap.Name, 2);
    await page.ScreenshotAsync(Path.Combine(outDir, "1-products.png"));

    await page.GoAsync($"{store}/cart");
    await page.WaitForAsync("document.querySelector('#cart tbody tr') !== null");
    Log($"Flow 1: cart: {await page.TextAsync("#cart tfoot")}");
    await page.GoAsync($"{store}/checkout");
    var orderUrl1 = await page.CheckoutAsync("Browser Tester", "1 Browser Way, Springfield", "pm_test_visa");
    var status1 = await page.WaitForStatusAsync(["Your order is complete."]);
    Log($"Flow 1: {orderUrl1}: \"{status1}\"; {await page.TextAsync("#order-status .alert")}");
    await page.ScreenshotAsync(Path.Combine(outDir, "1-completed.png"));

    // Flow 2: the same (now returning) customer orders over 5000: declined, compensated.
    foreach (var (product, quantity) in LinesOver(stock, 5000m))
    {
        await page.GoAsync($"{store}/?category={Uri.EscapeDataString(product.Category)}");
        await page.WaitForAsync("document.querySelectorAll('.product-card').length > 0");
        await page.AddToCartAsync(product.Name, quantity);
    }

    await page.GoAsync($"{store}/checkout");
    await page.WaitForAsync("document.querySelector('#checkout .card') !== null");
    Log($"Flow 2: checkout summary: {await page.TextAsync("#checkout .card .fw-semibold")}");
    var orderUrl2 = await page.CheckoutAsync("Browser Tester", "1 Browser Way, Springfield", "pm_test_amex");
    var status2 = await page.WaitForStatusAsync(["We couldn't complete your order and reversed any charge and stock hold."]);
    Log($"Flow 2: {orderUrl2}: \"{status2}\"; {await page.TextAsync("#order-status .alert")}");
    await page.ScreenshotAsync(Path.Combine(outDir, "2-compensated.png"));

    // Flow 3: a new customer's first order over 1000: held for review.
    await page.ClickAndNavigateAsync("form[action='/Account/Logout'] button");
    var email3 = $"browser-{Guid.NewGuid():N}@example.test";
    await page.GoAsync($"{store}/Account/Register");
    await page.FillAsync("#Email", email3);
    await page.FillAsync("#Password", "passw0rd1");
    await page.FillAsync("#ConfirmPassword", "passw0rd1");
    await page.ClickAndNavigateAsync("form button[type=submit]");
    Log($"Flow 3: registered {email3}");
    foreach (var (product, quantity) in LinesOver(stock, 1000m))
    {
        await page.GoAsync($"{store}/?category={Uri.EscapeDataString(product.Category)}");
        await page.WaitForAsync("document.querySelectorAll('.product-card').length > 0");
        await page.AddToCartAsync(product.Name, quantity);
    }

    await page.GoAsync($"{store}/checkout");
    var orderUrl3 = await page.CheckoutAsync("Review Tester", "2 Review Road, Springfield", "pm_test_mastercard");
    var status3 = await page.WaitForStatusAsync(["Your order is held for a quick manual review."]);
    await Task.Delay(5000); // and it stays there
    Log($"Flow 3: {orderUrl3}: \"{status3}\" (5 s later: \"{await page.TextAsync("#order-status .alert .fw-semibold")}\")");
    await page.ScreenshotAsync(Path.Combine(outDir, "3-pending-review.png"));

    // And the field errors: an empty shipping form, with no payment method picked.
    await page.GoAsync($"{store}/");
    await page.WaitForAsync("document.querySelectorAll('.product-card').length > 0");
    await page.AddToCartAsync(cheap.Name, 1);
    await page.GoAsync($"{store}/checkout");
    await page.WaitForAsync("document.querySelector('#checkout form') !== null");
    await page.EvalAsync("document.querySelector('#checkout button[type=submit]').click()");
    await page.WaitForAsync("document.querySelectorAll('#checkout .is-invalid').length > 0");
    Log($"Field errors: {await page.EvalAsync("[...document.querySelectorAll('#checkout .invalid-feedback')].map(e => e.textContent.trim()).filter(t => t).join(' | ')")}");
    await page.ScreenshotAsync(Path.Combine(outDir, "4-field-errors.png"));
}
finally
{
    edge.Kill(entireProcessTree: true);
}

static void Log(string line) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {line}");

static async Task<List<Stocked>> StockAsync(HttpClient http, string inventoryUrl)
{
    var page = await http.GetFromJsonAsync<JsonObject>($"{inventoryUrl}/v1/products?take=100");
    return page!["items"]!.AsArray()
        .Select(p => new Stocked(p!["name"]!.GetValue<string>(), p["category"]!.GetValue<string>(), p["price"]!.GetValue<decimal>(), p["stockLevel"]!.GetValue<int>()))
        .Where(p => p.Stock > 0)
        .OrderByDescending(p => p.Price)
        .ToList();
}

static List<(Stocked, int)> LinesOver(List<Stocked> stock, decimal threshold)
{
    var lines = new List<(Stocked, int)>();
    var total = 0m;
    foreach (var product in stock)
    {
        var quantity = Math.Min(Math.Min(10, product.Stock - 1), (int)Math.Floor((threshold - total) / product.Price) + 1);
        if (quantity < 1)
        {
            continue;
        }

        lines.Add((product, quantity));
        total += product.Price * quantity;
        if (total > threshold)
        {
            return lines;
        }
    }

    throw new InvalidOperationException("Not enough stock.");
}

record Stocked(string Name, string Category, decimal Price, int Stock);

sealed class Cdp
{
    private readonly ClientWebSocket _socket = new();
    private int _id;

    public static async Task<Cdp> ConnectAsync(string url)
    {
        var cdp = new Cdp();
        await cdp._socket.ConnectAsync(new Uri(url), CancellationToken.None);
        await cdp.SendAsync("Page.enable");
        return cdp;
    }

    public async Task<JsonNode?> SendAsync(string method, object? parameters = null)
    {
        var id = Interlocked.Increment(ref _id);
        var message = JsonSerializer.Serialize(new { id, method, @params = parameters ?? new { } });
        await _socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, CancellationToken.None);
        while (true)
        {
            var buffer = new MemoryStream();
            WebSocketReceiveResult result;
            var chunk = new byte[64 * 1024];
            do
            {
                result = await _socket.ReceiveAsync(chunk, CancellationToken.None);
                buffer.Write(chunk, 0, result.Count);
            }
            while (!result.EndOfMessage);

            var reply = JsonNode.Parse(buffer.ToArray())!;
            if (reply["id"]?.GetValue<int>() == id)
            {
                if (reply["error"] is { } error)
                {
                    throw new InvalidOperationException($"{method}: {error}");
                }

                return reply["result"];
            }
        }
    }

    public async Task<string> EvalAsync(string expression)
    {
        var result = await SendAsync("Runtime.evaluate", new { expression, awaitPromise = true, returnByValue = true });
        if (result!["exceptionDetails"] is { } ex)
        {
            throw new InvalidOperationException($"JS error in `{expression}`: {ex}");
        }

        return result["result"]!["value"]?.ToString() ?? string.Empty;
    }

    public async Task WaitForAsync(string condition, int seconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (await EvalAsync($"!!({condition})") == "true")
            {
                return;
            }

            await Task.Delay(250);
        }

        throw new TimeoutException($"Timed out waiting for {condition} on {await EvalAsync("location.href")}");
    }

    public async Task GoAsync(string url)
    {
        await SendAsync("Page.navigate", new { url });
        await WaitForAsync($"location.href.startsWith({JsonSerializer.Serialize(url.Split('?')[0])}) && document.readyState === 'complete'");
    }

    public Task<string> TextAsync(string selector) =>
        EvalAsync($"(document.querySelector({JsonSerializer.Serialize(selector)})?.innerText ?? '').replace(/\\s+/g, ' ').trim()");

    /// <summary>Types into a field as a user would (value, then the input event Vue listens to).</summary>
    public Task FillAsync(string selector, string value) =>
        EvalAsync($"(() => {{ const e = document.querySelector({JsonSerializer.Serialize(selector)}); e.focus(); e.value = {JsonSerializer.Serialize(value)}; e.dispatchEvent(new Event('input', {{ bubbles: true }})); e.dispatchEvent(new Event('change', {{ bubbles: true }})); }})()");

    public async Task ClickAndNavigateAsync(string selector)
    {
        var before = await EvalAsync("performance.timeOrigin");
        await EvalAsync($"document.querySelector({JsonSerializer.Serialize(selector)}).click()");
        await WaitForAsync($"performance.timeOrigin != {before} && document.readyState === 'complete'");
    }

    /// <summary>On the product list (filtered to the product's category): set the quantity and
    /// click "Add to cart" on the product's card, paging until it's found, then wait for the
    /// confirmation.</summary>
    public async Task AddToCartAsync(string name, int quantity)
    {
        for (var pageNo = 0; pageNo < 10; pageNo++)
        {
            var found = await EvalAsync($$"""
                (() => {
                  const card = [...document.querySelectorAll('.product-card')].find(c => c.querySelector('.card-title').textContent.trim() === {{JsonSerializer.Serialize(name)}});
                  if (!card) return 'no';
                  const input = card.querySelector('input[type=number]');
                  input.value = '{{quantity}}';
                  input.dispatchEvent(new Event('input', { bubbles: true }));
                  card.querySelector('button').click();
                  return 'yes';
                })()
                """);
            if (found == "yes")
            {
                await WaitForAsync("document.querySelector('#product-list .alert-success') !== null || document.querySelector('#product-list .alert-danger') !== null");
                var error = await TextAsync("#product-list .alert-danger");
                if (error.Length > 0)
                {
                    throw new InvalidOperationException($"Adding {name}: {error}");
                }

                return;
            }

            await EvalAsync("[...document.querySelectorAll('.page-link')].find(b => b.textContent.trim() === 'Next').click()");
            await Task.Delay(800);
        }

        throw new InvalidOperationException($"{name} not found on the product list.");
    }

    /// <summary>Fills the checkout form, picks the payment method and places the order; returns the
    /// status page's URL.</summary>
    public async Task<string> CheckoutAsync(string recipient, string address, string token)
    {
        await WaitForAsync("document.querySelector('#recipientName') !== null");
        await FillAsync("#recipientName", recipient);
        await FillAsync("#address", address);
        await EvalAsync($"document.getElementById({JsonSerializer.Serialize(token)}).click()");
        await EvalAsync("document.querySelector('#checkout button[type=submit]').click()");
        await WaitForAsync("location.pathname.startsWith('/orders/') && document.readyState === 'complete'");
        return await EvalAsync("location.pathname");
    }

    /// <summary>Waits on the status page (which polls by itself) for one of the texts.</summary>
    public async Task<string> WaitForStatusAsync(string[] texts)
    {
        var condition = string.Join(" || ", texts.Select(t => $"(document.querySelector('#order-status .alert .fw-semibold')?.textContent.trim() === {JsonSerializer.Serialize(t)})"));
        await WaitForAsync(condition, seconds: 90);
        return await TextAsync("#order-status .alert .fw-semibold");
    }

    public async Task ScreenshotAsync(string path)
    {
        var shot = await SendAsync("Page.captureScreenshot", new { format = "png", captureBeyondViewport = true });
        await File.WriteAllBytesAsync(path, Convert.FromBase64String(shot!["data"]!.GetValue<string>()));
    }
}
