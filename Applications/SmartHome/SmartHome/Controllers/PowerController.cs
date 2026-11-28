using System.Text.Json;
using Atomic.SmartHome.Services;
using Microsoft.AspNetCore.Mvc;

namespace Atomic.SmartHome.Controllers;

[ApiController]
[Route("api/capabilities/power")]
public sealed class PowerController(ILogger<PowerController> logger) : ControllerBase
{
    private IPowerControl Power => HttpContext.RequestServices.GetRequiredService<IPowerControl>();

    [HttpGet("devices")]
    public async Task<IActionResult> GetDevices(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        return await ExecuteAsync(async () => Ok(await Power.GetDevicesAsync(ct)), ct);
    }

    [HttpPut("devices/{id}")]
    public async Task<IActionResult> SetPower(string id, SetPowerRequest request, CancellationToken ct)
    {
        var origin = Request.Headers.Origin.ToString();
        var expected = $"{Request.Scheme}://{Request.Host}";
        if ((origin.Length > 0 && !string.Equals(origin, expected, StringComparison.Ordinal))
            || !Request.HasJsonContentType() || Request.Headers["Sec-Fetch-Site"] == "cross-site")
        {
            return StatusCode(403, new { error = "Use same-origin JSON requests." });
        }
        Response.Headers.CacheControl = "no-store";
        return await ExecuteAsync(async () => Ok(await Power.SetPowerAsync(id, request.IsOn, ct)), ct);
    }

    private async Task<IActionResult> ExecuteAsync(Func<Task<IActionResult>> action, CancellationToken ct)
    {
        try
        {
            return await action();
        }
        catch (KeyNotFoundException)
        {
            return Problem(statusCode: 404, title: "Power device was not found.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException
            or TimeoutException or JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Power capability operation failed");
            return Problem(statusCode: 503, title: "Power device or hub is unavailable, or its state could not be verified.");
        }
    }
}

public sealed record SetPowerRequest
{
    public required bool IsOn { get; init; }
}
