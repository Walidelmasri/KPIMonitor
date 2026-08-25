using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;                  // ClaimsPrincipal
using KPIMonitor.Data;
using KPIMonitor.Models;
using KPIMonitor.Services;
using KPIMonitor.Helpers;           // IEmployeeDirectory
using KPIMonitor.ViewModels;               // KpiEditModalVm
using KPIMonitor.Services.Abstractions;    // IKpiAccessService, IAdminAuthorizer, IKpiStatusService
using Microsoft.Extensions.Configuration;  // IConfiguration
namespace KPIMonitor.Controllers
{
    public class HomeController : Controller
    {
        private readonly ILogger<HomeController> _logger;
        private readonly AppDbContext _db;
        private readonly IKpiAccessService _acl;
        private readonly global::IAdminAuthorizer _admin;
        private readonly IEmployeeDirectory _dir;
        private readonly IConfiguration _cfg;
        private readonly TargetEditLockState _targetLock; // ✅ ADD

        public HomeController(
            ILogger<HomeController> logger,
            AppDbContext db,
            IKpiAccessService acl,
            global::IAdminAuthorizer admin,
            IEmployeeDirectory dir,
            IConfiguration cfg,
            TargetEditLockState targetLock) // ✅ ADD
        {
            _logger = logger;
            _db = db;
            _acl = acl;
            _admin = admin;
            _dir = dir;
            _cfg = cfg;
            _targetLock = targetLock; // ✅ ADD
        }


        // --------------------------
        // helpers
        // --------------------------
        private static string Sam(string? raw)
        {
            var s = raw ?? "";
            var bs = s.LastIndexOf('\\');             // DOMAIN\user
            if (bs >= 0 && bs < s.Length - 1) s = s[(bs + 1)..];
            var at = s.IndexOf('@');                  // user@domain
            if (at > 0) s = s[..at];
            return s.Trim();
        }
        private string Sam() => Sam(User?.Identity?.Name);

        private async Task<string?> MyEmpIdAsync(CancellationToken ct = default)
        {
            var sam = Sam();
            if (string.IsNullOrWhiteSpace(sam)) return null;
            var rec = await _dir.TryGetByUserIdAsync(sam, ct);
            return rec?.EmpId;
        }
        // ---- Admin helper (Admin OR SuperAdmin) ----
        // ---- Admin helper (Admin OR SuperAdmin) ----
        private bool IsAdminOrSuperAdmin()
        {
            var sam = Sam(); // "walid.salem" etc.
            if (string.IsNullOrWhiteSpace(sam)) return false;

            var admins = _cfg.GetSection("App:AdminUsers").Get<string[]>() ?? Array.Empty<string>();
            var supers = _cfg.GetSection("App:SuperAdminUsers").Get<string[]>() ?? Array.Empty<string>();

            bool inAdmins = admins.Any(a => string.Equals(a?.Trim(), sam, StringComparison.OrdinalIgnoreCase));
            bool inSupers = supers.Any(a => string.Equals(a?.Trim(), sam, StringComparison.OrdinalIgnoreCase));

            // Also allow your authorizer if it’s wired the same way
            try
            {
                if (_admin?.IsSuperAdmin(User) == true) return true;

                var m = _admin?.GetType().GetMethod("IsAdmin", new[] { typeof(ClaimsPrincipal) });
                if (m != null && (bool)m.Invoke(_admin, new object[] { User })!) return true;
            }
            catch { /* ignore */ }

            return inAdmins || inSupers;
        }
        [HttpPost]

        public async Task<IActionResult> AdminSetKpiStatus(decimal kpiId, string status)
        {
            if (!IsAdminOrSuperAdmin())
                return StatusCode(403, new { ok = false, error = "Not allowed." });

            status = (status ?? "").Trim().ToLowerInvariant();
            // normalize a few friendly aliases
            string Canon(string s)
            {
                s = s.Replace('_', ' ').Replace('-', ' ').Trim();
                return s switch
                {
                    "green" or "conforme" or "ok" => "green",
                    "orange" or "rattrapage" or "catching up" => "orange",
                    "red" or "ecart" or "needs attention" => "red",
                    "blue" or "attente" or "data missing" => "blue",
                    _ => "unknown"
                };
            }
            var canon = Canon(status);
            if (canon == "unknown")
                return BadRequest(new { ok = false, error = "Invalid status." });

            // Find latest active plan for this KPI (same pattern used elsewhere)
            var plan = await _db.KpiYearPlans
                .Include(p => p.Period)
                .AsNoTracking()
                .Where(p => p.KpiId == kpiId && p.IsActive == 1 && p.Period != null)
                .OrderByDescending(p => p.KpiYearPlanId)
                .FirstOrDefaultAsync();

            if (plan == null || plan.Period == null)
                return NotFound(new { ok = false, error = "No active plan found." });

            var year = plan.Period.Year;

            // Latest fact within that plan/year by StartDate
            var latestFact = await _db.KpiFacts
                .Include(f => f.Period)
                .Where(f => f.KpiId == kpiId
                         && f.IsActive == 1
                         && f.KpiYearPlanId == plan.KpiYearPlanId
                         && f.Period != null
                         && f.Period.Year == year)
                .OrderByDescending(f => f.Period!.StartDate)
                .FirstOrDefaultAsync();

            if (latestFact == null)
                return NotFound(new { ok = false, error = "No facts found for current plan year." });

            latestFact.StatusCode = canon;
            latestFact.LastChangedBy = string.IsNullOrWhiteSpace(latestFact.LastChangedBy) ? Sam() : latestFact.LastChangedBy;
            await _db.SaveChangesAsync();

            // Keep the UI consistent with your existing recompute pattern
            var statusSvc = HttpContext.RequestServices.GetRequiredService<IKpiStatusService>();
            await statusSvc.RecomputePlanYearAsync(latestFact.KpiYearPlanId, year);

            // Return the UI label/color you already use
            (string label, string color) ui = canon switch
            {
                "green" => ("Ok", "#28a745"),
                "orange" => ("Catching Up", "#fd7e14"),
                "red" => ("Needs Attention", "#dc3545"),
                "blue" => ("Data Missing", "#0d6efd"),
                _ => ("—", "")
            };

            return Ok(new { ok = true, raw = canon, label = ui.label, color = ui.color });
        }

        // --------------------------
        // Pages
        // --------------------------
        public IActionResult Index() => View();
        public IActionResult Privacy() => View();

        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult Error()
        {
            return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
        }

        // --------------------------
        // JSON endpoints used by Index.cshtml
        // --------------------------

        [HttpGet]
        public async Task<IActionResult> GetPillars()
        {
            var rows = await _db.DimPillars
                .AsNoTracking()
                .Where(p => p.IsActive == 1)
                .OrderBy(p => p.PillarCode)
                .Select(p => new
                {
                    p.PillarId,
                    p.PillarCode,
                    p.PillarName,
                    p.PillarNameAr
                })
                .ToListAsync();

            var data = rows.Select(p => new
            {
                id = p.PillarId,
                name = (p.PillarCode ?? "") + " — " + LocalizationHelper.Get(p.PillarNameAr, p.PillarName ?? "")
            });

            return Json(data);
        }

        [HttpGet]
        public async Task<IActionResult> GetObjectives(decimal pillarId)
        {
            var rows = await _db.DimObjectives
                .AsNoTracking()
                .Where(o => o.PillarId == pillarId && o.IsActive == 1)
                .OrderBy(o => o.ObjectiveCode)
                .Select(o => new
                {
                    o.ObjectiveId,
                    o.ObjectiveCode,
                    o.ObjectiveName,
                    o.ObjectiveNameAr
                })
                .ToListAsync();

            var data = rows.Select(o => new
            {
                id = o.ObjectiveId,
                name = (o.ObjectiveCode ?? "") + " — " +
                       LocalizationHelper.Get(o.ObjectiveNameAr, o.ObjectiveName ?? "")
            });

            return Json(data);
        }
        [HttpGet]
        public async Task<IActionResult> GetKpiYearPlans(decimal kpiId, CancellationToken ct = default)
        {
            var plans = await _db.KpiYearPlans
                .AsNoTracking()
                .Include(p => p.Period)
                .Where(p => p.KpiId == kpiId && p.IsActive == 1 && p.Period != null)
                .OrderByDescending(p => p.Period!.Year)
                .ThenByDescending(p => p.KpiYearPlanId)
                .Select(p => new
                {
                    planId = p.KpiYearPlanId,
                    year = p.Period!.Year,
                    label = p.Period!.Year.ToString()
                })
                .ToListAsync(ct);

            return Json(plans);
        }

        [HttpGet]
        public async Task<IActionResult> GetKpis(decimal objectiveId)
        {
            var rows = await _db.DimKpis
                .AsNoTracking()
                .Where(k => k.ObjectiveId == objectiveId && k.IsActive == 1)
                .OrderBy(k => k.KpiCode)
                .Select(k => new
                {
                    k.KpiId,
                    k.KpiCode,
                    k.KpiName,
                    k.KpiNameAr,
                    k.PillarId,
                    k.ObjectiveId
                })
                .ToListAsync();

            var data = rows.Select(k => new
            {
                id = k.KpiId,
                name = (k.KpiCode ?? "") + " — " +
                       LocalizationHelper.Get(k.KpiNameAr, k.KpiName ?? ""),
                pillarId = k.PillarId,
                objectiveId = k.ObjectiveId
            });

            return Json(data);
        }

        // The big one: meta + period series + 5-year targets
        [HttpGet]
        public async Task<IActionResult> GetKpiSummary(decimal kpiId, decimal? planId)
        {
            KpiYearPlan? plan = null;

            if (planId.HasValue)
            {
                plan = await _db.KpiYearPlans
                    .Include(p => p.Period)
                    .AsNoTracking()
                    .Where(p => p.KpiYearPlanId == planId.Value
                             && p.KpiId == kpiId
                             && p.IsActive == 1
                             && p.Period != null)
                    .FirstOrDefaultAsync();
            }

            // fallback: keep existing behavior (latest)
            plan ??= await _db.KpiYearPlans
                .Include(p => p.Period)
                .AsNoTracking()
                .Where(p => p.KpiId == kpiId && p.IsActive == 1 && p.Period != null)
                .OrderByDescending(p => p.KpiYearPlanId)
                .FirstOrDefaultAsync();


            var planYearPlanId = plan?.KpiYearPlanId ?? 0;
            var canEdit = plan != null && await _acl.CanEditPlanAsync(planYearPlanId, User);

            if (plan == null || plan.Period == null)
            {
                return Json(new
                {
                    meta = new
                    {
                        owner = "—",
                        editor = "—",
                        valueType = "—",
                        unit = "—",
                        priority = (int?)null,
                        statusLabel = "—",
                        statusColor = "",
                        statusRaw = ""
                    },
                    chart = new
                    {
                        labels = Array.Empty<string>(),
                        actual = Array.Empty<decimal?>(),
                        target = Array.Empty<decimal?>(),
                        forecast = Array.Empty<decimal?>(),
                        yearTargets = Array.Empty<object>()
                    },
                    table = Array.Empty<object>()
                });
            }

            int planYear = plan.Period.Year;
            async Task<string> ResolveEmployeeDisplayAsync(string? empId, string? fallback)
            {
                if (!string.IsNullOrWhiteSpace(empId))
                {
                    var emp = await _dir.TryGetByEmpIdAsync(empId);
                    if (emp != null)
                    {
                        var chosen = LocalizationHelper.Get(emp.Value.NameAr, emp.Value.NameEng);
                        if (!string.IsNullOrWhiteSpace(chosen))
                            return chosen;
                    }
                }

                return string.IsNullOrWhiteSpace(fallback) ? "—" : fallback!;
            }
            var facts = await _db.KpiFacts
                .Include(f => f.Period)
                .AsNoTracking()
                .Where(f => f.KpiId == kpiId
                         && f.IsActive == 1
                         && f.KpiYearPlanId == plan.KpiYearPlanId
                         && f.Period != null
                         && f.Period.Year == planYear)
                .OrderBy(f => f.Period!.StartDate)
                .ToListAsync();
            // --- Final period value (Dec for monthly, Q4 for quarterly) ---
            // Prefer Actual, else Forecast.
            bool isMonthly = facts.Any(f => f.Period != null && f.Period.MonthNum.HasValue);

            var finalFact = isMonthly
                ? facts.LastOrDefault(f => f.Period != null && f.Period.MonthNum == 12)
                : facts.LastOrDefault(f => f.Period != null && f.Period.QuarterNum == 4);

            decimal? finalPeriodValue = null;
            if (finalFact != null)
            {
                if (finalFact.ActualValue.HasValue) finalPeriodValue = finalFact.ActualValue.Value;
                else if (finalFact.ForecastValue.HasValue) finalPeriodValue = finalFact.ForecastValue.Value;
            }

            var factIds = facts.Select(f => f.KpiFactId).ToList();

            var pendingFactIds = await _db.KpiFactChanges
                .AsNoTracking()
                .Where(ch => ch.ApprovalStatus == "pending" && factIds.Contains(ch.KpiFactId))
                .Select(ch => ch.KpiFactId)
                .Distinct()
                .ToListAsync();

            var pendingSet = new HashSet<decimal>(pendingFactIds);

            static string LabelFor(DimPeriod p)
            {
                if (p.MonthNum.HasValue) return $"{p.Year} — {new DateTime(p.Year, p.MonthNum.Value, 1):MMM}";
                if (p.QuarterNum.HasValue) return $"{p.Year} — Q{p.QuarterNum.Value}";
                return p.Year.ToString();
            }

            var labels = facts.Select(f => LabelFor(f.Period!)).ToList();
            var actual = facts.Select(f => (decimal?)f.ActualValue).ToList();
            var target = facts.Select(f => (decimal?)f.TargetValue).ToList();
            var forecast = facts.Select(f => (decimal?)f.ForecastValue).ToList();

            var lastWithStatus = facts.LastOrDefault(f => !string.IsNullOrWhiteSpace(f.StatusCode));
            string? latestStatusCode = lastWithStatus?.StatusCode;

            (string label, string color) status = latestStatusCode?.Trim().ToLowerInvariant() switch
            {
                "green" => ("Ok", "#28a745"),
                "red" => ("Needs Attention", "#dc3545"),
                "orange" => ("Catching Up", "#fd7e14"),
                "blue" => ("Data Missing", "#0d6efd"),
                "conforme" => ("Ok", "#28a745"),
                "ecart" => ("Needs Attention", "#dc3545"),
                "rattrapage" => ("Catching Up", "#fd7e14"),
                "attente" => ("Data Missing", "#0d6efd"),
                _ => ("—", "")
            };

            var fy = await _db.KpiFiveYearTargets
                .AsNoTracking()
                .Where(t => t.KpiId == kpiId && t.IsActive == 1)
                .OrderByDescending(t => t.BaseYear)
                .FirstOrDefaultAsync();

            var yearTargets = new List<object>();

            if (fy != null)
            {
                var currentYear = DateTime.UtcNow.Year;
                var fiveYearEnd = fy.BaseYear + 4;

                // Load historical facts once for the five-year window.
                // Completed years use their final Actual (December or Q4).
                var historicalFacts = await _db.KpiFacts
                    .Include(f => f.Period)
                    .AsNoTracking()
                    .Where(f => f.KpiId == kpiId
                             && f.IsActive == 1
                             && f.Period != null
                             && f.Period.Year >= fy.BaseYear
                             && f.Period.Year <= fiveYearEnd
                             && f.Period.Year < currentYear)
                    .ToListAsync();

                var historicalActuals = historicalFacts
                    .GroupBy(f => f.Period!.Year)
                    .Select(group =>
                    {
                        var isMonthlyYear = group.Any(f => f.Period!.MonthNum.HasValue);

                        var finalFact = isMonthlyYear
                            ? group.FirstOrDefault(f => f.Period!.MonthNum == 12)
                            : group.FirstOrDefault(f => f.Period!.QuarterNum == 4);

                        return new
                        {
                            Year = group.Key,
                            Actual = finalFact?.ActualValue
                        };
                    })
                    .Where(x => x.Actual.HasValue)
                    .ToDictionary(x => x.Year, x => x.Actual!.Value);

                void Add(int offset, decimal? targetValue)
                {
                    var year = fy.BaseYear + offset;

                    // Past year: use the final actual when it exists.
                    if (year < currentYear &&
                        historicalActuals.TryGetValue(year, out var actualValue))
                    {
                        yearTargets.Add(new
                        {
                            year,
                            value = actualValue,
                            isActual = true
                        });

                        return;
                    }

                    // Current/future year, or historical year with no final actual:
                    // preserve the five-year target.
                    if (targetValue.HasValue)
                    {
                        yearTargets.Add(new
                        {
                            year,
                            value = targetValue.Value,
                            isActual = false
                        });
                    }
                }

                Add(0, fy.Period1Value);
                Add(1, fy.Period2Value);
                Add(2, fy.Period3Value);
                Add(3, fy.Period4Value);
                Add(4, fy.Period5Value);
            }

            var table = facts.Select(f => new
            {
                id = f.KpiFactId,
                period = LabelFor(f.Period!),
                startDate = f.Period?.StartDate?.ToString("yyyy-MM-dd") ?? "—",
                endDate = f.Period?.EndDate?.ToString("yyyy-MM-dd") ?? "—",

                actual = f.ActualValue?.ToString("0.###"),
                target = f.TargetValue?.ToString("0.###"),
                forecast = f.ForecastValue?.ToString("0.###"),
                statusCode = f.StatusCode,
                lastBy = f.LastChangedBy,

                hasPending = pendingSet.Contains(f.KpiFactId)
            }).ToList();

            var kpi = await _db.DimKpis
                .Include(x => x.Objective)
                    .ThenInclude(o => o.Pillar)
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.KpiId == kpiId);

            var meta = new
            {
                title = LocalizationHelper.Get(kpi?.KpiNameAr, kpi?.KpiName ?? "—"),
                code = kpi?.KpiCode ?? "",
                pillarCode = kpi?.Objective?.Pillar?.PillarCode ?? "",
                objectiveCode = kpi?.Objective?.ObjectiveCode ?? "",

                owner = await ResolveEmployeeDisplayAsync(plan.OwnerEmpId, plan.Owner),
                editor = string.IsNullOrWhiteSpace(plan.Editor2EmpId) && string.IsNullOrWhiteSpace(plan.Editor2)
    ? await ResolveEmployeeDisplayAsync(plan.EditorEmpId, plan.Editor)
    : $"{await ResolveEmployeeDisplayAsync(plan.EditorEmpId, plan.Editor)} / {await ResolveEmployeeDisplayAsync(plan.Editor2EmpId, plan.Editor2)}",
                valueType = string.IsNullOrWhiteSpace(plan.Frequency)
    ? "—"
    : plan.Frequency.Trim(),
                unit = string.IsNullOrWhiteSpace(plan.Unit) ? "—" : plan.Unit,
                priority = plan.Priority,
                statusLabel = status.label,
                statusColor = status.color,
                statusRaw = string.IsNullOrWhiteSpace(latestStatusCode) ? "" : latestStatusCode,

                planId = planYearPlanId,
                canEdit = canEdit,

                // inside: var meta = new { ... }
                canAdminSetStatus = IsAdminOrSuperAdmin(),
            };

            return Json(new
            {
                meta,
                chart = new
                {
                    labels,
                    actual,
                    target,
                    forecast,
                    yearTargets
                },
                table
            });
        }

        [HttpGet]
        public async Task<IActionResult> GetKpiFact(decimal id)
        {
            var f = await _db.KpiFacts.AsNoTracking()
                .Include(x => x.Period)
                .FirstOrDefaultAsync(x => x.KpiFactId == id && x.IsActive == 1);

            if (f == null) return NotFound();

            return Json(new
            {
                id = f.KpiFactId,
                period = f.Period != null
                    ? (f.Period.MonthNum.HasValue ? $"{f.Period.Year} — {new DateTime(f.Period.Year, f.Period.MonthNum.Value, 1):MMM}"
                       : f.Period.QuarterNum.HasValue ? $"{f.Period.Year} — Q{f.Period.QuarterNum.Value}"
                       : f.Period.Year.ToString())
                    : "—",
                actual = f.ActualValue,
                target = f.TargetValue,
                forecast = f.ForecastValue,
                statusCode = f.StatusCode
            });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> UpdateKpiFact(
            [Bind("KpiFactId,ActualValue,TargetValue, ForecastValue,StatusCode, LastChangedBy")] KpiFact input,
            decimal? pillarId, decimal? objectiveId, decimal? kpiId)
        {
            if (input == null || input.KpiFactId == 0)
                return BadRequest("Missing id.");

            var fact = await _db.KpiFacts.FirstOrDefaultAsync(x => x.KpiFactId == input.KpiFactId);
            if (fact == null) return NotFound("Fact not found.");
            if (!await _acl.CanEditPlanAsync(fact.KpiYearPlanId, User))
            {
                if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
                    return StatusCode(403, new { ok = false, error = "You do not have access to edit these facts." });

                return Forbid();
            }

            fact.ActualValue = input.ActualValue;
            fact.TargetValue = input.TargetValue;
            fact.ForecastValue = input.ForecastValue;
            fact.StatusCode = input.StatusCode;

            fact.LastChangedBy = string.IsNullOrWhiteSpace(input.LastChangedBy)
                ? fact.LastChangedBy
                : input.LastChangedBy;
            await _db.SaveChangesAsync();

            // Recompute plan-year so status reflects the freshly-saved values
            var statusSvc = HttpContext.RequestServices.GetRequiredService<IKpiStatusService>();
            var yr = await _db.DimPeriods.Where(p => p.PeriodId == fact.PeriodId)
                                         .Select(p => p.Year)
                                         .FirstAsync();
            await statusSvc.RecomputePlanYearAsync(fact.KpiYearPlanId, yr);

            if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
                return Ok(new { ok = true });

            return RedirectToAction("Index", "Home", new { pillarId, objectiveId, kpiId });
        }

        // GET: modal with grid
        [HttpGet]
        public async Task<IActionResult> EditKpiFactsModal(decimal kpiId, decimal? planId)
        {
            try
            {
                KpiYearPlan? plan = null;

                if (planId.HasValue)
                {
                    plan = await _db.KpiYearPlans
                        .Include(p => p.Period)
                        .AsNoTracking()
                        .Where(p => p.KpiYearPlanId == planId.Value
                                 && p.KpiId == kpiId
                                 && p.IsActive == 1
                                 && p.Period != null)
                        .FirstOrDefaultAsync();
                }

                plan ??= await _db.KpiYearPlans
                    .Include(p => p.Period)
                    .AsNoTracking()
                    .Where(p => p.KpiId == kpiId && p.IsActive == 1 && p.Period != null)
                    .OrderByDescending(p => p.KpiYearPlanId)
                    .FirstOrDefaultAsync();


                if (plan == null || plan.Period == null)
                    return Content("No active year plan found for this KPI.", "text/plain");

                var canEdit = await _acl.CanEditPlanAsync(plan.KpiYearPlanId, User);
                if (!canEdit) return StatusCode(403, "Not allowed");

                int year = plan.Period.Year;

                var kpi = await _db.DimKpis
                    .Include(x => x.Objective)
                        .ThenInclude(o => o.Pillar)
                    .AsNoTracking()
                    .FirstOrDefaultAsync(k => k.KpiId == kpiId);

                string pillarCode = kpi?.Objective?.Pillar?.PillarCode ?? "";
                string objectiveCode = kpi?.Objective?.ObjectiveCode ?? "";
                string kpiCode = kpi?.KpiCode ?? "";
                string left = string.Join('.', new[] { pillarCode, objectiveCode }.Where(s => !string.IsNullOrWhiteSpace(s)));
                string prefix = string.Join(' ', new[] { left, kpiCode }.Where(s => !string.IsNullOrWhiteSpace(s)));
                var localizedKpiName = LocalizationHelper.Get(kpi?.KpiNameAr, kpi?.KpiName ?? "—");
                string displayTitle = string.IsNullOrWhiteSpace(prefix) ? localizedKpiName : $"{prefix} — {localizedKpiName}";
                var facts = await _db.KpiFacts
                    .Include(f => f.Period)
                    .AsNoTracking()
                    .Where(f => f.KpiId == kpiId
                             && f.IsActive == 1
                             && f.KpiYearPlanId == plan.KpiYearPlanId
                             && f.Period != null
                             && f.Period.Year == year)
                    .OrderBy(f => f.Period!.StartDate)
                    .ToListAsync();

                bool isMonthly = facts.Any(f => f.Period!.MonthNum.HasValue);
                var isSuper = _admin.IsSuperAdmin(User);

                var vm = new KpiEditModalVm
                {
                    KpiId = kpiId,
                    Year = year,
                    IsMonthly = isMonthly,
                    KpiName = displayTitle,
                    Unit = string.IsNullOrWhiteSpace(plan.Unit) ? "—" : plan.Unit,
                    IsSuperAdmin = isSuper,
                    CanEditTargets = isSuper || _targetLock.IsUnlocked
                };
                vm.Actuals ??= new Dictionary<int, decimal?>();
                vm.Forecasts ??= new Dictionary<int, decimal?>();
                vm.EditableActualKeys ??= new HashSet<int>();
                vm.EditableForecastKeys ??= new HashSet<int>();
                vm.Targets ??= new Dictionary<int, decimal?>();

                if (isMonthly)
                {
                    for (int m = 1; m <= 12; m++)
                    {
                        var f = facts.FirstOrDefault(x => x.Period!.MonthNum == m);
                        vm.Actuals[m] = f?.ActualValue;
                        vm.Forecasts[m] = f?.ForecastValue;
                        vm.Targets[m] = f?.TargetValue;
                    }

                    var w = PeriodEditPolicy.ComputeMonthlyWindow(year, DateTime.UtcNow, User);
                    vm.EditableActualKeys = new HashSet<int>(w.ActualMonths ?? Enumerable.Empty<int>());
                    vm.EditableForecastKeys = new HashSet<int>(w.ForecastMonths ?? Enumerable.Empty<int>());
                }
                else
                {
                    for (int q = 1; q <= 4; q++)
                    {
                        var f = facts.FirstOrDefault(x => x.Period!.QuarterNum == q);
                        vm.Actuals[q] = f?.ActualValue;
                        vm.Forecasts[q] = f?.ForecastValue;
                        vm.Targets[q] = f?.TargetValue;
                    }

                    var w = PeriodEditPolicy.ComputeQuarterlyWindow(year, DateTime.UtcNow, User);
                    vm.EditableActualKeys = new HashSet<int>(w.ActualQuarters ?? Enumerable.Empty<int>());
                    vm.EditableForecastKeys = new HashSet<int>(w.ForecastQuarters ?? Enumerable.Empty<int>());
                }

                return PartialView("_EditKpiFactsModal", vm);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "EditKpiFactsModal failed for KPI {KpiId}", kpiId);

                if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
                    return StatusCode(500, $"EditKpiFactsModal error: {ex.GetType().Name}: {ex.Message}");

                throw;
            }
        }

        // --------------------------
        // Roles for roles card
        // --------------------------
        [HttpGet]
        public async Task<IActionResult> MyKpiRoles(int? pillarId, int? objectiveId, CancellationToken ct = default)
        {
            var myEmp = await MyEmpIdAsync(ct);
            if (string.IsNullOrWhiteSpace(myEmp))
                return Json(new { editor = Array.Empty<object>(), owner = Array.Empty<object>() });

            var plans = _db.KpiYearPlans
                .AsNoTracking()
                .Include(p => p.Kpi)
                    .ThenInclude(k => k.Objective!)
                        .ThenInclude(o => o.Pillar)
                .Where(p => p.IsActive == 1 && p.Kpi != null);

            if (pillarId.HasValue)
                plans = plans.Where(p => p.Kpi!.PillarId == pillarId.Value);

            if (objectiveId.HasValue)
                plans = plans.Where(p => p.Kpi!.ObjectiveId == objectiveId.Value);

            var baseQuery = plans.Select(p => new
            {
                p.KpiId,
                p.Kpi!.PillarId,
                p.Kpi!.ObjectiveId,
                PillarCode = p.Kpi!.Objective!.Pillar!.PillarCode,
                ObjectiveCode = p.Kpi!.Objective!.ObjectiveCode,
                KpiCode = p.Kpi!.KpiCode,
                KpiName = p.Kpi!.KpiName,
                KpiNameAr = p.Kpi!.KpiNameAr
            });

            var editorRaw = await baseQuery
                .Where(p => _db.KpiYearPlans.Any(q =>
                    q.IsActive == 1 &&
                    q.KpiId == p.KpiId &&
                    (
                        (q.EditorEmpId != null && q.EditorEmpId == myEmp) ||
                        (q.Editor2EmpId != null && q.Editor2EmpId == myEmp)
                    )))
                .ToListAsync(ct);

            var ownerRaw = await baseQuery
                .Where(p => _db.KpiYearPlans.Any(q =>
                    q.IsActive == 1 &&
                    q.KpiId == p.KpiId &&
                    q.OwnerEmpId != null &&
                    q.OwnerEmpId == myEmp))
                .ToListAsync(ct);

            string Label(dynamic x)
            {
                var left = string.Join('.',
                    new[] { x.PillarCode as string, x.ObjectiveCode as string }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));

                var code = string.IsNullOrWhiteSpace(x.KpiCode as string)
                    ? ""
                    : (left?.Length > 0 ? $" {x.KpiCode}" : x.KpiCode);

                var head = (left?.Length > 0 ? left : "") + code;
                var name = LocalizationHelper.Get(x.KpiNameAr as string, x.KpiName as string ?? "-");

                return string.IsNullOrWhiteSpace(head) ? name : $"{head} — {name}";
            }

            var editor = editorRaw
                .GroupBy(x => x.KpiId)
                .Select(g =>
                {
                    var f = g.First();
                    return new
                    {
                        id = f.KpiId,
                        pillarId = f.PillarId,
                        objectiveId = f.ObjectiveId,
                        text = Label(f)
                    };
                })
                .OrderBy(x => x.text)
                .Take(200)
                .ToList();

            var owner = ownerRaw
                .GroupBy(x => x.KpiId)
                .Select(g =>
                {
                    var f = g.First();
                    return new
                    {
                        id = f.KpiId,
                        pillarId = f.PillarId,
                        objectiveId = f.ObjectiveId,
                        text = Label(f)
                    };
                })
                .OrderBy(x => x.text)
                .Take(200)
                .ToList();

            return Json(new { editor, owner });
        }

        // --------------------------
        // Dashboard summary (latest-status-only)
        // --------------------------
        [HttpGet]
        public async Task<IActionResult> GetDashboardSummary(CancellationToken ct = default)
        {
            // Latest active plan id per KPI
            var latestPlanIds = await _db.KpiYearPlans
                .AsNoTracking()
                .Where(p => p.IsActive == 1 && p.PeriodId != null)
                .GroupBy(p => p.KpiId)
                .Select(g => g.Max(p => p.KpiYearPlanId))
                .ToListAsync(ct);

            if (latestPlanIds.Count == 0)
            {
                return Json(new
                {
                    kpiStatus = new { green = 0, orange = 0, red = 0, blue = 0, unknown = 0 },
                    actionStatus = new { todo = 0, inprogress = 0, done = 0, other = 0 },
                    trend = (object?)null,
                    updatedAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm")
                });
            }

            var planTriples = await _db.KpiYearPlans
                .AsNoTracking()
                .Where(p => latestPlanIds.Contains(p.KpiYearPlanId))
                .Select(p => new { p.KpiId, p.KpiYearPlanId, Year = p.Period!.Year })
                .ToListAsync(ct);

            var planIdSet = latestPlanIds.ToHashSet();

            var facts = await _db.KpiFacts
                .AsNoTracking()
                .Where(f => f.IsActive == 1
                         && f.StatusCode != null
                         && planIdSet.Contains(f.KpiYearPlanId))
                .Select(f => new
                {
                    f.KpiId,
                    f.KpiYearPlanId,
                    f.StatusCode,
                    PeriodYear = f.Period!.Year,
                    Start = f.Period!.StartDate
                })
                .ToListAsync(ct);

            var planByPlanId = planTriples.ToDictionary(x => x.KpiYearPlanId, x => x);
            var sameYearFacts = facts.Where(f =>
            {
                if (!planByPlanId.TryGetValue(f.KpiYearPlanId, out var p)) return false;
                return f.PeriodYear == p.Year;
            });

            var latestStatusPerKpi = sameYearFacts
                .GroupBy(f => f.KpiId)
                .Select(g => g.OrderByDescending(x => x.KpiYearPlanId)
                              .ThenByDescending(x => x.Start)
                              .Select(x => x.StatusCode)
                              .FirstOrDefault())
                .ToList();

            static string CanonStatus(string? code)
            {
                var s = (code ?? "").Trim().ToLowerInvariant();
                return s switch
                {
                    "green" or "conforme" or "ok" => "green",
                    "red" or "ecart" or "needs attention" => "red",
                    "orange" or "rattrapage" or "catching up" => "orange",
                    "blue" or "attente" or "data missing" => "blue",
                    _ => "unknown"
                };
            }

            var kpiCounts = latestStatusPerKpi
                .Select(CanonStatus)
                .GroupBy(s => s)
                .ToDictionary(g => g.Key, g => g.Count());

            int KC(string k) => kpiCounts.TryGetValue(k, out var n) ? n : 0;
            var kpiStatus = new
            {
                green = KC("green"),
                orange = KC("orange"),
                red = KC("red"),
                blue = KC("blue"),
                unknown = KC("unknown")
            };

            // Action plans (exact 3 statuses)
            var actionStatusRaw = await _db.KpiActions
                .AsNoTracking()
                .Where(a => a.StatusCode != null)
                .Select(a => a.StatusCode!)
                .ToListAsync(ct);

            static string CanonAction(string code)
            {
                var s = (code ?? "").Trim().ToLowerInvariant();
                s = s.Replace('_', ' ').Replace('-', ' ').Replace("  ", " ");

                if (s == "to do" || s == "todo")
                    return "todo";

                // Handle both "in progress" (with space) and "inprogress" (no space)
                if (s == "in progress" || s == "inprogress")
                    return "inprogress";

                if (s == "done")
                    return "done";

                return "other";
            }

            var actionCounts = actionStatusRaw
                .Select(CanonAction)
                .GroupBy(s => s)
                .ToDictionary(g => g.Key, g => g.Count());

            int AC(string k) => actionCounts.TryGetValue(k, out var n) ? n : 0;
            var actionStatus = new
            {
                todo = AC("todo"),
                inprogress = AC("inprogress"),
                done = AC("done"),
                other = AC("other")
            };

            return Json(new
            {
                kpiStatus,
                actionStatus,
                trend = (object?)null, // trend off
                updatedAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm")
            });
        }
        // --------------------------
        // Monthly "Red" trend (12 months for a given year)
        // --------------------------
        [HttpGet]
        public async Task<IActionResult> GetRedMonthlyTrend(int? year, CancellationToken ct = default)
        {
            int targetYear = year ?? DateTime.UtcNow.Year;

            // Latest active plan id per KPI (same as pies)
            var latestPlanIds = await _db.KpiYearPlans
                .AsNoTracking()
                .Where(p => p.IsActive == 1 && p.PeriodId != null)
                .GroupBy(p => p.KpiId)
                .Select(g => g.Max(p => p.KpiYearPlanId))
                .ToListAsync(ct);

            if (latestPlanIds.Count == 0)
            {
                return Json(new
                {
                    labels = new[] { "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" },
                    redCounts = Enumerable.Repeat(0, 12).ToArray(),
                    updatedAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm")
                });
            }

            // Pull the plan year for those plans (we only consider plans for targetYear)
            var planTriples = await _db.KpiYearPlans
                .AsNoTracking()
                .Where(p => latestPlanIds.Contains(p.KpiYearPlanId))
                .Select(p => new { p.KpiId, p.KpiYearPlanId, Year = p.Period!.Year })
                .ToListAsync(ct);

            var planIdsForYear = planTriples
                .Where(t => t.Year == targetYear)
                .Select(t => t.KpiYearPlanId)
                .ToHashSet();

            if (planIdsForYear.Count == 0)
            {
                return Json(new
                {
                    labels = new[] { "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" },
                    redCounts = Enumerable.Repeat(0, 12).ToArray(),
                    updatedAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm")
                });
            }

            // Facts for those planIds within the year (materialize minimal fields, then compute in-memory)
            var factRows = await _db.KpiFacts
                .AsNoTracking()
                .Where(f => f.IsActive == 1
                         && f.StatusCode != null
                         && planIdsForYear.Contains(f.KpiYearPlanId)
                         && f.Period != null
                         && f.Period.Year == targetYear)
                .Select(f => new
                {
                    f.KpiId,
                    f.KpiYearPlanId,
                    f.StatusCode,
                    MonthNum = f.Period!.MonthNum,       // null if quarterly
                    QuarterNum = f.Period!.QuarterNum,   // null if monthly
                    Start = f.Period!.StartDate
                })
                .ToListAsync(ct);

            // Canonicalize "red"
            static string CanonStatus(string? code)
            {
                var s = (code ?? "").Trim().ToLowerInvariant();
                return s switch
                {
                    "red" or "ecart" or "needs attention" => "red",
                    "green" or "conforme" or "ok" => "green",
                    "orange" or "rattrapage" or "catching up" => "orange",
                    "blue" or "attente" or "data missing" => "blue",
                    _ => "unknown"
                };
            }

            // Build red counts for each month [0..11]
            var redCounts = new int[12];

            // Group by KPI, compute that KPI's 12-month status (monthly direct, else quarterly spread)
            foreach (var g in factRows.GroupBy(r => r.KpiId))
            {
                var isMonthly = g.Any(r => r.MonthNum.HasValue);

                // For each month, store canonical status
                var monthStatus = new string?[12];

                if (isMonthly)
                {
                    // For each month, take the latest Status by Start
                    var latestByMonth = g
                        .Where(r => r.MonthNum.HasValue)
                        .GroupBy(r => r.MonthNum!.Value)
                        .Select(gg => gg.OrderByDescending(x => x.Start).First());

                    foreach (var mrec in latestByMonth)
                    {
                        int mi = Math.Clamp(mrec.MonthNum!.Value, 1, 12) - 1;
                        monthStatus[mi] = CanonStatus(mrec.StatusCode);
                    }
                }
                else
                {
                    // Quarterly KPI: pick the latest per quarter, then paint each quarter across its 3 months
                    var latestByQuarter = g
                        .Where(r => r.QuarterNum.HasValue)
                        .GroupBy(r => r.QuarterNum!.Value)
                        .Select(gg => gg.OrderByDescending(x => x.Start).First())
                        .ToDictionary(x => x.QuarterNum!.Value, x => CanonStatus(x.StatusCode));

                    // Fill Q1..Q4 blocks
                    for (int q = 1; q <= 4; q++)
                    {
                        if (!latestByQuarter.TryGetValue(q, out var status)) continue;
                        int startMonth = (q - 1) * 3; // 0,3,6,9
                        monthStatus[startMonth + 0] = status;
                        monthStatus[startMonth + 1] = status;
                        monthStatus[startMonth + 2] = status;
                    }
                }

                // === NEW STEP: carry forward last known status across months ===
                string lastStatus = null;
                for (int m = 0; m < 12; m++)
                {
                    if (!string.IsNullOrEmpty(monthStatus[m]))
                    {
                        // This month has an explicit status: remember it
                        lastStatus = monthStatus[m];
                    }
                    else if (!string.IsNullOrEmpty(lastStatus))
                    {
                        // No status for this month → inherit last known status
                        monthStatus[m] = lastStatus;
                    }
                }

                // This KPI contributes +1 to month if that month is "red"
                for (int i = 0; i < 12; i++)
                {
                    if (monthStatus[i] == "red") redCounts[i]++;
                }
            }

            return Json(new
            {
                labels = new[] { "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" },
                redCounts,
                updatedAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm")
            });
        }


        // --------------------------
        // NEW: List KPIs for a clicked summary segment (pie)
        // kind: "kpi" | "action"
        // code: "green"/"orange"/"red"/"blue"  OR  "todo"/"inprogress"/"done"
        // --------------------------
        [HttpGet]
        public async Task<IActionResult> GetKpisForSummarySegment(string kind, string code, CancellationToken ct = default)
        {
            kind = (kind ?? "").Trim().ToLowerInvariant();
            code = (code ?? "").Trim().ToLowerInvariant();

            // Helper to build label and ids
            async Task<List<object>> BuildKpiListAsync(IEnumerable<decimal> kpiIds)
            {
                var ids = kpiIds.Distinct().ToList();
                if (ids.Count == 0) return new List<object>();

                var rows = await _db.DimKpis
                    .AsNoTracking()
                    .Include(k => k.Objective!)
                        .ThenInclude(o => o.Pillar)
                    .Where(k => ids.Contains(k.KpiId))
                    .Select(k => new
                    {
                        k.KpiId,
                        k.PillarId,
                        k.ObjectiveId,
                        PillarCode = k.Objective!.Pillar!.PillarCode,
                        ObjectiveCode = k.Objective!.ObjectiveCode,
                        KpiCode = k.KpiCode,
                        KpiName = k.KpiName,
                        KpiNameAr = k.KpiNameAr
                    })
                    .ToListAsync(ct);

                string Label(dynamic x)
                {
                    var left = string.Join('.',
                        new[] { x.PillarCode as string, x.ObjectiveCode as string }
                        .Where(s => !string.IsNullOrWhiteSpace(s)));

                    var code2 = string.IsNullOrWhiteSpace(x.KpiCode as string)
                        ? ""
                        : (left?.Length > 0 ? $" {x.KpiCode}" : x.KpiCode);

                    var head = (left?.Length > 0 ? left : "") + code2;
                    var name = LocalizationHelper.Get(x.KpiNameAr as string, x.KpiName as string ?? "-");

                    return string.IsNullOrWhiteSpace(head) ? name : $"{head} — {name}";
                }

                return rows
                    .Select(r => new { id = r.KpiId, pillarId = r.PillarId, objectiveId = r.ObjectiveId, text = Label(r) })
                    .OrderBy(x => x.text)
                    .Cast<object>()
                    .ToList();
            }

            if (kind == "kpi")
            {
                // same latest-status-only logic, then filter by the canonical code
                var latestPlanIds = await _db.KpiYearPlans
                    .AsNoTracking()
                    .Where(p => p.IsActive == 1 && p.PeriodId != null)
                    .GroupBy(p => p.KpiId)
                    .Select(g => g.Max(p => p.KpiYearPlanId))
                    .ToListAsync(ct);

                var planTriples = await _db.KpiYearPlans
                    .AsNoTracking()
                    .Where(p => latestPlanIds.Contains(p.KpiYearPlanId))
                    .Select(p => new { p.KpiId, p.KpiYearPlanId, Year = p.Period!.Year })
                    .ToListAsync(ct);

                var planIdSet = latestPlanIds.ToHashSet();

                var facts = await _db.KpiFacts
                    .AsNoTracking()
                    .Where(f => f.IsActive == 1
                             && f.StatusCode != null
                             && planIdSet.Contains(f.KpiYearPlanId))
                    .Select(f => new
                    {
                        f.KpiId,
                        f.KpiYearPlanId,
                        f.StatusCode,
                        PeriodYear = f.Period!.Year,
                        Start = f.Period!.StartDate
                    })
                    .ToListAsync(ct);

                var planByPlanId = planTriples.ToDictionary(x => x.KpiYearPlanId, x => x);
                var sameYearFacts = facts.Where(f =>
                {
                    if (!planByPlanId.TryGetValue(f.KpiYearPlanId, out var p)) return false;
                    return f.PeriodYear == p.Year;
                });

                static string CanonStatus(string? s)
                {
                    s = (s ?? "").Trim().ToLowerInvariant();
                    return s switch
                    {
                        "green" or "conforme" or "ok" => "green",
                        "red" or "ecart" or "needs attention" => "red",
                        "orange" or "rattrapage" or "catching up" => "orange",
                        "blue" or "attente" or "data missing" => "blue",
                        _ => "unknown"
                    };
                }

                var latest = sameYearFacts
                    .GroupBy(f => f.KpiId)
                    .Select(g => g.OrderByDescending(x => x.KpiYearPlanId)
                                  .ThenByDescending(x => x.Start)
                                  .First())
                    .ToList();

                var filteredIds = latest
                    .Where(x => CanonStatus(x.StatusCode) == code)
                    .Select(x => x.KpiId);

                var list = await BuildKpiListAsync(filteredIds);
                return Json(new { items = list });
            }
            else if (kind == "action")
            {
                static string CanonAction(string s)
                {
                    s = (s ?? "").Trim().ToLowerInvariant();
                    s = s.Replace('_', ' ').Replace('-', ' ').Replace("  ", " ");
                    if (s == "to do" || s == "todo") return "todo";
                    if (s == "in progress") return "inprogress";
                    if (s == "done") return "done";
                    return "other";
                }

                var rows = await _db.KpiActions
                    .AsNoTracking()
                    .Where(a => a.StatusCode != null)
                    .Select(a => new { a.KpiId, a.StatusCode })
                    .ToListAsync(ct);

                var ids = rows
                    .Where(r => CanonAction(r.StatusCode!) == code)
                    .Select(r => r.KpiId);

                var list = await BuildKpiListAsync(ids.Where(x => x.HasValue).Select(x => x.Value));
                return Json(new { items = list });
            }

            return Json(new { items = Array.Empty<object>() });
        }
        [HttpGet]
        public async Task<IActionResult> ListKpisByKpiStatus(string status, CancellationToken ct = default)
        {
            // canon target
            string CanonStatus(string? code)
            {
                var s = (code ?? "").Trim().ToLowerInvariant();
                return s switch
                {
                    "green" or "conforme" or "ok" => "green",
                    "red" or "ecart" or "needs attention" => "red",
                    "orange" or "rattrapage" or "catching up" => "orange",
                    "blue" or "attente" or "data missing" => "blue",
                    _ => "unknown"
                };
            }
            var target = CanonStatus(status);

            // latest active plan per KPI
            var latestPlanIds = await _db.KpiYearPlans
                .AsNoTracking()
                .Where(p => p.IsActive == 1 && p.PeriodId != null)
                .GroupBy(p => p.KpiId)
                .Select(g => g.Max(p => p.KpiYearPlanId))
                .ToListAsync(ct);

            if (latestPlanIds.Count == 0) return Json(Array.Empty<object>());

            var planTriples = await _db.KpiYearPlans
                .AsNoTracking()
                .Where(p => latestPlanIds.Contains(p.KpiYearPlanId))
                .Select(p => new { p.KpiId, p.KpiYearPlanId, Year = p.Period!.Year })
                .ToListAsync(ct);

            var planIdSet = latestPlanIds.ToHashSet();

            // facts for those plans in the plan year
            var facts = await _db.KpiFacts
                .AsNoTracking()
                .Where(f => f.IsActive == 1 && f.StatusCode != null && planIdSet.Contains(f.KpiYearPlanId))
                .Select(f => new { f.KpiId, f.KpiYearPlanId, f.StatusCode, Year = f.Period!.Year, Start = f.Period!.StartDate })
                .ToListAsync(ct);

            var planByPlanId = planTriples.ToDictionary(x => x.KpiYearPlanId, x => x);
            var latestPerKpi = facts
                .Where(f => planByPlanId.TryGetValue(f.KpiYearPlanId, out var p) && f.Year == p.Year)
                .GroupBy(f => f.KpiId)
                .Select(g => g.OrderByDescending(x => x.KpiYearPlanId).ThenByDescending(x => x.Start).First())
                .Where(x => CanonStatus(x.StatusCode) == target)
                .Select(x => x.KpiId)
                .Distinct()
                .ToList();

            if (latestPerKpi.Count == 0) return Json(Array.Empty<object>());

            // label + path (pillar/objective) for chips
            var items = await _db.DimKpis
                .AsNoTracking()
                .Include(k => k.Objective)!.ThenInclude(o => o.Pillar)
                .Where(k => latestPerKpi.Contains(k.KpiId))
                .Select(k => new
                {
                    id = k.KpiId,
                    pillarId = k.PillarId,
                    objectiveId = k.ObjectiveId,
                    PillarCode = k.Objective!.Pillar!.PillarCode,
                    ObjectiveCode = k.Objective!.ObjectiveCode,
                    KpiCode = k.KpiCode,
                    KpiName = k.KpiName,
                    KpiNameAr = k.KpiNameAr
                })
                .ToListAsync(ct);

            string Label(dynamic x)
            {
                var left = string.Join('.', new[] { x.PillarCode as string, x.ObjectiveCode as string }.Where(s => !string.IsNullOrWhiteSpace(s)));
                var code2 = string.IsNullOrWhiteSpace(x.KpiCode as string) ? "" : (left?.Length > 0 ? $" {x.KpiCode}" : x.KpiCode);
                var head = (left?.Length > 0 ? left : "") + code2;
                var name = LocalizationHelper.Get(x.KpiNameAr as string, x.KpiName as string ?? "-");
                return string.IsNullOrWhiteSpace(head) ? name : $"{head} — {name}";
            }

            var chips = items
                .Select(f => new { id = f.id, pillarId = f.pillarId, objectiveId = f.objectiveId, text = Label(f) })
                .OrderBy(x => x.text)
                .Take(200)
                .ToList();

            return Json(chips);
        }

        [HttpGet]
        public async Task<IActionResult> ListKpisByActionStatus(string status, CancellationToken ct = default)
        {
            // canonicalize action status
            string CanonAction(string? s)
            {
                s = (s ?? "").Trim().ToLowerInvariant();
                return s switch
                {
                    "todo" => "todo",
                    "in progress" or "in-progress" or "doing" or "working" => "inprogress",
                    "done" or "completed" or "complete" => "done",
                    _ => "other"
                };
            }
            var target = CanonAction(status);

            // 1) Pull minimal data from SQL
            var actionRows = await _db.KpiActions
                .AsNoTracking()
                .Where(a => a.StatusCode != null)
                .Select(a => new { a.KpiId, a.StatusCode })
                .ToListAsync(ct); // <-- materialize here

            // 2) Now use your local function in memory
            var kpiIds = actionRows
                .Select(a => new { a.KpiId, Canon = CanonAction(a.StatusCode!) })
                .Where(x => x.Canon == target)
                .Select(x => x.KpiId)
                .Distinct()
                .ToList();


            if (kpiIds.Count == 0) return Json(Array.Empty<object>());

            var items = await _db.DimKpis
                .AsNoTracking()
                .Include(k => k.Objective)!.ThenInclude(o => o.Pillar)
                .Where(k => kpiIds.Contains(k.KpiId))
                .Select(k => new
                {
                    id = k.KpiId,
                    pillarId = k.PillarId,
                    objectiveId = k.ObjectiveId,
                    PillarCode = k.Objective!.Pillar!.PillarCode,
                    ObjectiveCode = k.Objective!.ObjectiveCode,
                    KpiCode = k.KpiCode,
                    KpiName = k.KpiName,
                    KpiNameAr = k.KpiNameAr

                })
                .ToListAsync(ct);

            string Label(dynamic x)
            {
                var left = string.Join('.', new[] { x.PillarCode as string, x.ObjectiveCode as string }.Where(s => !string.IsNullOrWhiteSpace(s)));
                var code2 = string.IsNullOrWhiteSpace(x.KpiCode as string) ? "" : (left?.Length > 0 ? $" {x.KpiCode}" : x.KpiCode);
                var head = (left?.Length > 0 ? left : "") + code2;
                var name = LocalizationHelper.Get(x.KpiNameAr as string, x.KpiName as string ?? "-");
                return string.IsNullOrWhiteSpace(head) ? name : $"{head} — {name}";
            }

            var chips = items
                .Select(f => new { id = f.id, pillarId = f.pillarId, objectiveId = f.objectiveId, text = Label(f) })
                .OrderBy(x => x.text)
                .Take(200)
                .ToList();

            return Json(chips);
        }
        [HttpGet]
        public async Task<IActionResult> GetRedShareByPillar(CancellationToken ct = default)
        {
            // Latest active plan per KPI (same as elsewhere)
            var latestPlanIds = await _db.KpiYearPlans
                .AsNoTracking()
                .Where(p => p.IsActive == 1 && p.PeriodId != null)
                .GroupBy(p => p.KpiId)
                .Select(g => g.Max(p => p.KpiYearPlanId))
                .ToListAsync(ct);

            if (latestPlanIds.Count == 0)
                return Json(new { items = Array.Empty<object>() });

            // Map plan -> year (limit facts to plan's year)
            var planTriples = await _db.KpiYearPlans
                .AsNoTracking()
                .Where(p => latestPlanIds.Contains(p.KpiYearPlanId))
                .Select(p => new { p.KpiId, p.KpiYearPlanId, Year = p.Period!.Year })
                .ToListAsync(ct);

            var planById = planTriples.ToDictionary(x => x.KpiYearPlanId, x => x);
            var planIdSet = latestPlanIds.ToHashSet();

            // Facts (minimal); we’ll pick latest per KPI within plan year
            var facts = await _db.KpiFacts
                .AsNoTracking()
                .Where(f => f.IsActive == 1 && f.StatusCode != null && planIdSet.Contains(f.KpiYearPlanId))
                .Select(f => new
                {
                    f.KpiId,
                    f.KpiYearPlanId,
                    f.StatusCode,
                    PeriodYear = f.Period!.Year,
                    Start = f.Period!.StartDate
                })
                .ToListAsync(ct);

            var sameYearFacts = facts.Where(f =>
            {
                if (!planById.TryGetValue(f.KpiYearPlanId, out var p)) return false;
                return f.PeriodYear == p.Year;
            });

            static string Canon(string? code)
            {
                var s = (code ?? "").Trim().ToLowerInvariant();
                return s switch
                {
                    "green" or "ok" or "conforme" => "green",
                    "orange" or "catching up" or "rattrapage" => "orange",
                    "red" or "needs attention" or "ecart" => "red",
                    "blue" or "data missing" or "attente" => "blue",
                    _ => "unknown"
                };
            }

            // Latest status per KPI (respects monthly/quarterly via Start desc)
            var latest = sameYearFacts
                .GroupBy(f => f.KpiId)
                .Select(g => g.OrderByDescending(x => x.KpiYearPlanId).ThenByDescending(x => x.Start).First())
                .ToList();

            var latestStatusByKpi = latest.ToDictionary(x => x.KpiId, x => Canon(x.StatusCode));

            // Pull pillar mapping for ALL active KPIs so denominator is ALL KPIs in pillar
            var pillarRows = await _db.DimKpis
                .AsNoTracking()
                .Include(k => k.Objective)!.ThenInclude(o => o.Pillar)
                .Where(k => k.IsActive == 1 && k.Objective != null && k.Objective.Pillar != null)
                .Select(k => new
                {
                    k.KpiId,
                    PillarId = k.Objective!.Pillar!.PillarId,
                    PillarCode = k.Objective!.Pillar!.PillarCode,
                    PillarName = k.Objective!.Pillar!.PillarName,
                    PillarNameAr = k.Objective!.Pillar!.PillarNameAr
                })
                .ToListAsync(ct);

            var items = pillarRows
                .GroupBy(x => new { x.PillarId, x.PillarCode, x.PillarName, x.PillarNameAr })
                .Select(g =>
                {
                    var allKpisInPillar = g.Select(r => r.KpiId).Distinct().ToList();
                    var total = allKpisInPillar.Count;
                    var red = allKpisInPillar.Count(kid => latestStatusByKpi.TryGetValue(kid, out var s) && s == "red");
                    var pct = total == 0 ? 0.0 : (double)red / total;

                    var displayName = LocalizationHelper.Get(g.Key.PillarNameAr, g.Key.PillarName ?? "");

                    return new
                    {
                        pillarId = g.Key.PillarId,
                        pillarCode = g.Key.PillarCode ?? "",
                        pillarName = string.IsNullOrWhiteSpace(displayName) ? $"Pillar {g.Key.PillarId}" : displayName,
                        red,
                        total,
                        pct
                    };
                })
                            // order by numeric portion of PillarCode (fallback to int.MaxValue)
                            .OrderBy(x =>
                            {
                                var digits = new string(x.pillarCode.Where(char.IsDigit).ToArray());
                                return int.TryParse(digits, out var n) ? n : int.MaxValue;
                            })
                            .ToList();

            return Json(new { items });
        }


        [HttpGet]
        public async Task<IActionResult> GetRedKpisForPillar(decimal pillarId, CancellationToken ct = default)
        {
            // Latest active plan id per KPI
            var latestPlanIds = await _db.KpiYearPlans
                .AsNoTracking()
                .Where(p => p.IsActive == 1 && p.PeriodId != null)
                .GroupBy(p => p.KpiId)
                .Select(g => g.Max(p => p.KpiYearPlanId))
                .ToListAsync(ct);

            if (latestPlanIds.Count == 0)
                return Json(new { items = Array.Empty<object>() });

            var planTriples = await _db.KpiYearPlans
                .AsNoTracking()
                .Where(p => latestPlanIds.Contains(p.KpiYearPlanId))
                .Select(p => new { p.KpiId, p.KpiYearPlanId, Year = p.Period!.Year })
                .ToListAsync(ct);

            var planById = planTriples.ToDictionary(x => x.KpiYearPlanId, x => x);
            var planIdSet = latestPlanIds.ToHashSet();

            var facts = await _db.KpiFacts
                .AsNoTracking()
                .Where(f => f.IsActive == 1
                         && f.StatusCode != null
                         && planIdSet.Contains(f.KpiYearPlanId))
                .Select(f => new
                {
                    f.KpiId,
                    f.KpiYearPlanId,
                    f.StatusCode,
                    PeriodYear = f.Period!.Year,
                    Start = f.Period!.StartDate
                })
                .ToListAsync(ct);

            var sameYearFacts = facts.Where(f =>
            {
                if (!planById.TryGetValue(f.KpiYearPlanId, out var p)) return false;
                return f.PeriodYear == p.Year;
            });

            var latest = sameYearFacts
                .GroupBy(f => f.KpiId)
                .Select(g => g.OrderByDescending(x => x.KpiYearPlanId)
                              .ThenByDescending(x => x.Start)
                              .Select(x => new { x.KpiId, x.StatusCode })
                              .First())
                .ToList();

            static string CanonStatus(string? code)
            {
                var s = (code ?? "").Trim().ToLowerInvariant();
                return s switch
                {
                    "green" or "conforme" or "ok" => "green",
                    "red" or "ecart" or "needs attention" => "red",
                    "orange" or "rattrapage" or "catching up" => "orange",
                    "blue" or "attente" or "data missing" => "blue",
                    _ => "unknown"
                };
            }

            var redIds = latest
                .Where(x => CanonStatus(x.StatusCode) == "red")
                .Select(x => x.KpiId)
                .ToHashSet();

            // Chip-ready rows (same fields you use elsewhere to build labels)
            var itemsRaw = await _db.DimKpis
                .AsNoTracking()
                .Include(k => k.Objective!)
                    .ThenInclude(o => o.Pillar)
                .Where(k => redIds.Contains(k.KpiId) && k.Objective!.PillarId == pillarId)
                .Select(k => new
                {
                    id = k.KpiId,
                    pillarId = k.Objective!.PillarId,
                    objectiveId = k.ObjectiveId,
                    PillarCode = k.Objective!.Pillar!.PillarCode,
                    ObjectiveCode = k.Objective!.ObjectiveCode,
                    KpiCode = k.KpiCode,
                    KpiName = k.KpiName,
                    KpiNameAr = k.KpiNameAr
                })
                .ToListAsync(ct);

            var items = itemsRaw
                .Select(x =>
                {
                    var left = string.Join('.',
                        new[] { x.PillarCode, x.ObjectiveCode }
                        .Where(s => !string.IsNullOrWhiteSpace(s)));

                    var code2 = string.IsNullOrWhiteSpace(x.KpiCode)
                        ? ""
                        : (left.Length > 0 ? $" {x.KpiCode}" : x.KpiCode);

                    var head = left + code2;
                    var name = LocalizationHelper.Get(x.KpiNameAr, x.KpiName ?? "-");
                    var text = string.IsNullOrWhiteSpace(head) ? name : $"{head} — {name}";

                    return new
                    {
                        id = x.id,
                        pillarId = x.pillarId,
                        objectiveId = x.objectiveId,
                        text
                    };
                })
                .OrderBy(x => x.text)
                .Take(300)
                .ToList();

            return Json(new { items });
        }
        [HttpGet]
        public async Task<IActionResult> GetLatestStatusChanges(CancellationToken ct = default)
        {
            // Latest active plan per KPI
            var latestPlanIds = await _db.KpiYearPlans
                .AsNoTracking()
                .Where(p => p.IsActive == 1 && p.PeriodId != null)
                .GroupBy(p => p.KpiId)
                .Select(g => g.Max(p => p.KpiYearPlanId))
                .ToListAsync(ct);

            if (latestPlanIds.Count == 0)
                return Json(new { toGreen = 0, toOrange = 0, toRed = 0, toBlue = 0, changed = 0, checkedCount = 0 });

            // Plan -> Year (restrict facts to plan's year)
            var plans = await _db.KpiYearPlans
                .AsNoTracking()
                .Where(p => latestPlanIds.Contains(p.KpiYearPlanId))
                .Select(p => new { p.KpiId, p.KpiYearPlanId, Year = p.Period!.Year })
                .ToListAsync(ct);

            var planYearById = plans.ToDictionary(x => x.KpiYearPlanId, x => x.Year);
            var planIdSet = latestPlanIds.ToHashSet();

            // Minimal facts sample
            var facts = await _db.KpiFacts
                .AsNoTracking()
                .Where(f => f.IsActive == 1
                         && f.StatusCode != null
                         && planIdSet.Contains(f.KpiYearPlanId))
                .Select(f => new
                {
                    f.KpiId,
                    f.KpiYearPlanId,
                    f.StatusCode,
                    PeriodYear = f.Period!.Year,
                    Start = f.Period!.StartDate
                })
                .ToListAsync(ct);

            // Only same-year as the plan
            var sameYear = facts.Where(f => planYearById.TryGetValue(f.KpiYearPlanId, out var y) && f.PeriodYear == y);

            // Latest two per KPI (order: plan desc, start desc)
            var pairs = sameYear
                .GroupBy(f => f.KpiId)
                .Select(g => g.OrderByDescending(x => x.KpiYearPlanId)
                              .ThenByDescending(x => x.Start)
                              .Take(2)
                              .ToList())
                .ToList();

            static string Canon(string? code)
            {
                var s = (code ?? "").Trim().ToLowerInvariant();
                return s switch
                {
                    "green" or "conforme" or "ok" => "green",
                    "red" or "ecart" or "needs attention" => "red",
                    "orange" or "rattrapage" or "catching up" => "orange",
                    "blue" or "attente" or "data missing" => "blue",
                    _ => "unknown"
                };
            }

            int toGreen = 0, toOrange = 0, toRed = 0, toBlue = 0, changed = 0, checkedCount = 0;

            foreach (var list in pairs)
            {
                if (list.Count == 0) continue;
                checkedCount++;
                var curr = Canon(list[0].StatusCode);
                string? prev = null;
                if (list.Count >= 2) prev = Canon(list[1].StatusCode);

                if (!string.IsNullOrEmpty(prev) && prev != "unknown" && curr != "unknown" && prev != curr)
                {
                    changed++;
                    switch (curr)
                    {
                        case "green": toGreen++; break;
                        case "orange": toOrange++; break;
                        case "red": toRed++; break;
                        case "blue": toBlue++; break;
                    }
                }
            }

            return Json(new { toGreen, toOrange, toRed, toBlue, changed, checkedCount });
        }
        // --------------------------
        // Turned-to list (chip list under bullets)
        // --------------------------
        [HttpGet]
        public async Task<IActionResult> GetKpisTurned(string to, CancellationToken ct = default)
        {
            // normalize: green|orange|red|blue
            if (string.IsNullOrWhiteSpace(to)) return Json(new { items = Array.Empty<object>() });
            var code = to.Trim().ToLowerInvariant();
            if (code is not ("green" or "orange" or "red" or "blue"))
                return Json(new { items = Array.Empty<object>() });

            // Latest active plan per KPI (same pattern you use elsewhere)
            var latestPlanIds = await _db.KpiYearPlans
                .AsNoTracking()
                .Where(p => p.IsActive == 1 && p.PeriodId != null)
                .GroupBy(p => p.KpiId)
                .Select(g => g.Max(p => p.KpiYearPlanId))
                .ToListAsync(ct);

            if (latestPlanIds.Count == 0)
                return Json(new { items = Array.Empty<object>() });

            // Map plan -> year (restrict facts to plan's own year)
            var planTriples = await _db.KpiYearPlans
                .AsNoTracking()
                .Where(p => latestPlanIds.Contains(p.KpiYearPlanId))
                .Select(p => new { p.KpiId, p.KpiYearPlanId, Year = p.Period!.Year })
                .ToListAsync(ct);

            var planYearById = planTriples.ToDictionary(x => x.KpiYearPlanId, x => x.Year);
            var planIdSet = latestPlanIds.ToHashSet();

            // Pull minimal facts; keep ordering to compute "latest two"
            var facts = await _db.KpiFacts
                .AsNoTracking()
                .Where(f => f.IsActive == 1
                         && f.StatusCode != null
                         && planIdSet.Contains(f.KpiYearPlanId))
                .Select(f => new
                {
                    f.KpiId,
                    f.KpiYearPlanId,
                    f.StatusCode,
                    PeriodYear = f.Period!.Year,
                    Start = f.Period!.StartDate
                })
                .ToListAsync(ct);

            static string Canon(string? s)
            {
                s = (s ?? "").Trim().ToLowerInvariant();
                return s switch
                {
                    "green" or "conforme" or "ok" => "green",
                    "red" or "ecart" or "needs attention" => "red",
                    "orange" or "rattrapage" or "catching up" => "orange",
                    "blue" or "attente" or "data missing" => "blue",
                    _ => "unknown"
                };
            }

            // For each KPI, take the latest two facts (within plan year); keep those whose status changed to the requested code.
            var turnedIds = facts
                .Where(f => planYearById.TryGetValue(f.KpiYearPlanId, out var y) && f.PeriodYear == y)
                .GroupBy(f => f.KpiId)
                .Select(g => g.OrderByDescending(x => x.KpiYearPlanId)
                              .ThenByDescending(x => x.Start)
                              .Take(2)
                              .ToList())
                .Where(pair =>
                {
                    if (pair.Count < 2) return false;
                    var now = Canon(pair[0].StatusCode);
                    var prev = Canon(pair[1].StatusCode);
                    return prev != "unknown" && now == code && prev != now;
                })
                .Select(pair => pair[0].KpiId)
                .Distinct()
                .ToList();

            if (turnedIds.Count == 0) return Json(new { items = Array.Empty<object>() });

            // Build chip labels robustly (no null-forgiving on navigations)
            var rows = await _db.DimKpis
                .AsNoTracking()
                .Include(k => k.Objective)!.ThenInclude(o => o.Pillar)
                .Where(k => turnedIds.Contains(k.KpiId))
                .Select(k => new
                {
                    k.KpiId,
                    k.PillarId,
                    k.ObjectiveId,
                    PillarCode = k.Objective != null && k.Objective.Pillar != null ? k.Objective.Pillar.PillarCode : null,
                    ObjectiveCode = k.Objective != null ? k.Objective.ObjectiveCode : null,
                    KpiCode = k.KpiCode,
                    KpiName = k.KpiName,
                    KpiNameAr = k.KpiNameAr
                })
                .ToListAsync(ct);

            string Label(dynamic x)
            {
                var left = string.Join('.',
                    new[] { x.PillarCode as string, x.ObjectiveCode as string }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));

                var code2 = string.IsNullOrWhiteSpace(x.KpiCode as string)
                    ? ""
                    : (left?.Length > 0 ? $" {x.KpiCode}" : x.KpiCode);

                var head = (left?.Length > 0 ? left : "") + code2;
                var name = LocalizationHelper.Get(x.KpiNameAr as string, x.KpiName as string ?? "-");

                return string.IsNullOrWhiteSpace(head) ? name : $"{head} — {name}";
            }

            var items = rows
                .Select(r => new
                {
                    id = r.KpiId,
                    pillarId = r.PillarId,
                    objectiveId = r.ObjectiveId,
                    text = Label(r)
                })
                .OrderBy(x => x.text)
                .Take(300)
                .ToList();

            return Json(new { items });
        }
        // --------------------------
        // YearPlan Comments (Dashboard)
        // --------------------------

        [HttpGet]
        public async Task<IActionResult> GetYearPlanComment(decimal planId)
        {
            if (planId <= 0) return BadRequest(new { ok = false, error = "Invalid planId." });

            var row = await _db.KpiYearPlanComments
                .AsNoTracking()
                .Where(x => x.KpiYearPlanId == planId)
                .Select(x => new { x.CommentText })
                .FirstOrDefaultAsync();

            return Ok(new
            {
                ok = true,
                text = row?.CommentText ?? ""
            });
        }
        [HttpPost]
        // [ValidateAntiForgeryToken]
        public async Task<IActionResult> ToggleTargetLock(CancellationToken ct)
        {
            if (!_admin.IsSuperAdmin(User))
                return StatusCode(403, "SuperAdmin only");

            var who = User?.Identity?.Name ?? "system";
            var unlocked = await _targetLock.ToggleAsync(who, ct);
            return Json(new { ok = true, unlocked = _targetLock.IsUnlocked });
        }
        [HttpGet]
        public IActionResult GetTargetLockState()
        {
            if (!_admin.IsSuperAdmin(User))
                return StatusCode(403, "SuperAdmin only");

            return Json(new { unlocked = _targetLock.IsUnlocked });
        }

        [HttpPost]
        public async Task<IActionResult> SaveYearPlanComment(decimal planId, string? text)
        {
            if (planId <= 0) return BadRequest(new { ok = false, error = "Invalid planId." });

            // Editor-only (same rule as facts editing)
            if (!await _acl.CanEditPlanAsync(planId, User))
                return StatusCode(403, new { ok = false, error = "You do not have access to edit this comment." });

            var existing = await _db.KpiYearPlanComments
                .FirstOrDefaultAsync(x => x.KpiYearPlanId == planId);

            if (existing == null)
            {
                existing = new KpiYearPlanComment
                {
                    KpiYearPlanId = planId,
                    CommentText = text ?? ""
                };
                _db.KpiYearPlanComments.Add(existing);
            }
            else
            {
                existing.CommentText = text ?? "";
            }

            await _db.SaveChangesAsync();
            return Ok(new { ok = true });
        }

    }
}