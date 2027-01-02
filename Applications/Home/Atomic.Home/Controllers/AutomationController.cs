using Atomic.Scheduling;
using Atomic.Home.Services.Implementation;
using Microsoft.AspNetCore.Mvc;

namespace Atomic.Home.Controllers;

[ApiController]
[Route("api/automations")]
public class AutomationController(AutomationStore store, AutomationEngine engine) : ControllerBase
{
    [HttpGet] public IActionResult Get() => Ok(new { rules = store.Read(), status = engine.Status() });
    [HttpPost("{id:guid}/schedule")]
    public IActionResult Schedule(Guid id)
    {
        if (!store.Read().Any(rule => rule.Id == id && rule.Trigger == "time"))
            return NotFound(new { error = "Save this scheduled automation before editing its schedule." });
        try { SchedulerJobs.Open(SchedulerJobs.Home(id)); return NoContent(); }
        catch (System.ComponentModel.Win32Exception) { return StatusCode(503, new { error = "Install ATOMIC Scheduler to edit schedules." }); }
    }

    [HttpPut] public IActionResult Put([FromBody] AutomationRule[] rules)
    {
        try { store.Save(rules); return NoContent(); }
        catch (ArgumentException e) { return BadRequest(new { error = e.Message }); }
    }
}
