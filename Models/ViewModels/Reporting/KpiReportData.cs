using KPIMonitor.Models;

namespace KPIMonitor.Models.ViewModels.Reporting;

public sealed record KpiReportData(int Year, DateTime GeneratedUtc, IReadOnlyList<KpiReportEntry> Entries);

public sealed record KpiReportEntry(
    DimPillar Pillar,
    DimObjective Objective,
    DimKpi Kpi,
    KpiYearPlan Plan,
    IReadOnlyList<KpiReportFact> Facts,
    string? Comment);

public sealed record KpiReportFact(KpiFact Fact, DimPeriod Period);
