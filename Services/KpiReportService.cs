using KPIMonitor.Data;
using KPIMonitor.Models.ViewModels.Reporting;
using Microsoft.EntityFrameworkCore;

namespace KPIMonitor.Services;

public sealed class KpiReportService(AppDbContext db)
{
    public async Task<KpiReportData> GetCurrentYearAsync(CancellationToken ct = default)
    {
        var generatedRiyadh = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(3));
        var year = generatedRiyadh.Year;

        var eligible =
            from plan in db.KpiYearPlans.AsNoTracking()
            join period in db.DimPeriods.AsNoTracking() on plan.PeriodId equals period.PeriodId
            join kpi in db.DimKpis.AsNoTracking() on plan.KpiId equals kpi.KpiId
            join objective in db.DimObjectives.AsNoTracking() on kpi.ObjectiveId equals objective.ObjectiveId
            join pillar in db.DimPillars.AsNoTracking() on objective.PillarId equals pillar.PillarId
            where plan.IsActive == 1 && period.IsActive == 1 && period.Year == year
                && period.MonthNum == null && period.QuarterNum == null
                && kpi.IsActive == 1 && objective.IsActive == 1 && pillar.IsActive == 1
            select new { Plan = plan, Kpi = kpi, Objective = objective, Pillar = pillar };

        var plans = await eligible.ToListAsync(ct);
        if (plans.Count == 0)
            return new KpiReportData(year, generatedRiyadh, Array.Empty<KpiReportEntry>());

        var facts = await (
            from fact in db.KpiFacts.AsNoTracking()
            join plan in eligible on fact.KpiYearPlanId equals plan.Plan.KpiYearPlanId
            join period in db.DimPeriods.AsNoTracking() on fact.PeriodId equals period.PeriodId
            where fact.IsActive == 1 && period.IsActive == 1 && period.Year == year
                && fact.KpiId == plan.Kpi.KpiId
            select new { Fact = fact, Period = period }).ToListAsync(ct);

        var comments = await (
            from comment in db.KpiYearPlanComments.AsNoTracking()
            join plan in eligible on comment.KpiYearPlanId equals plan.Plan.KpiYearPlanId
            select new { comment.KpiYearPlanId, comment.CommentText }).ToListAsync(ct);

        var eligibleKpiIds = eligible.Select(x => x.Kpi.KpiId).Distinct();
        var fiveYearTargets = await db.KpiFiveYearTargets.AsNoTracking()
            .Where(t => t.IsActive == 1 && t.BaseYear <= year && t.BaseYear >= year - 4
                && eligibleKpiIds.Contains(t.KpiId))
            .ToListAsync(ct);

        var fiveYearByKpi = fiveYearTargets.GroupBy(t => t.KpiId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(t => t.BaseYear)
                .ThenByDescending(t => t.KpiFiveYearTargetId).First());

        var factsByPlan = facts.ToLookup(x => x.Fact.KpiYearPlanId);
        var commentsByPlan = comments.ToDictionary(x => x.KpiYearPlanId, x => x.CommentText);

        var entries = plans
            .OrderBy(x => x.Pillar.PillarCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Pillar.PillarId)
            .ThenBy(x => x.Objective.ObjectiveCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Objective.ObjectiveId)
            .ThenBy(x => x.Kpi.KpiCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Kpi.KpiId)
            .ThenBy(x => x.Plan.KpiYearPlanId)
            .Select(x => new KpiReportEntry(x.Pillar, x.Objective, x.Kpi, x.Plan,
                factsByPlan[x.Plan.KpiYearPlanId]
                    .OrderBy(f => f.Period.StartDate ?? DateTime.MaxValue)
                    .ThenBy(f => f.Period.MonthNum ?? (f.Period.QuarterNum * 3) ?? 0)
                    .ThenBy(f => f.Period.PeriodId)
                    .ThenBy(f => f.Fact.KpiFactId)
                    .Select(f => new KpiReportFact(f.Fact, f.Period)).ToList(),
                commentsByPlan.GetValueOrDefault(x.Plan.KpiYearPlanId),
                fiveYearByKpi.GetValueOrDefault(x.Kpi.KpiId)))
            .ToList();

        return new KpiReportData(year, generatedRiyadh, entries);
    }
}
