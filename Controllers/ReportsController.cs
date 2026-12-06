using KPIMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KPIMonitor.Controllers;

[Authorize]
public sealed class ReportsController(KpiReportService reports, ExcelReportService excel) : Controller
{
    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Excel(CancellationToken ct)
    {
        var report = await reports.GetCurrentYearAsync(ct);
        var bytes = excel.Generate(report, ct);
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"BADEA-KPI-Report-{report.Year}.xlsx");
    }
}
