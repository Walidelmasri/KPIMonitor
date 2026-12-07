using KPIMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KPIMonitor.Controllers;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ReportsController(KpiReportService reports, ExcelReportService excel) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Options(CancellationToken ct)
    {
        var currentYear = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(3)).Year;
        var years = await reports.GetAvailableYearsAsync(currentYear, ct);
        return Json(new { currentYear, years });
    }

    [HttpGet]
    public async Task<IActionResult> Excel([FromQuery] int[]? additionalYears, bool includeGraphs = false, CancellationToken ct = default)
    {
        if (!ModelState.IsValid) return BadRequest("Invalid reporting options.");
        var years = (additionalYears ?? Array.Empty<int>()).Distinct().ToArray();
        if (years.Length > 0)
        {
            var currentYear = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(3)).Year;
            var available = await reports.GetAvailableYearsAsync(currentYear, ct);
            if (years.Any(y => !available.Contains(y)))
                return BadRequest("A selected historical year is unavailable. Reopen the report options and try again.");
        }
        var report = await reports.GetReportAsync(years, includeGraphs, ct);
        var bytes = excel.Generate(report, ct);
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"BADEA-KPI-Report-{report.Year}.xlsx");
    }
}
