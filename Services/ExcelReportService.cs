using System.Globalization;
using ClosedXML.Excel;
using KPIMonitor.Models;
using KPIMonitor.Models.ViewModels.Reporting;

namespace KPIMonitor.Services;

public sealed class ExcelReportService(IWebHostEnvironment environment)
{
    private static readonly XLColor Dark = XLColor.FromHtml("#173D35");
    private static readonly XLColor Green = XLColor.FromHtml("#1CA76A");
    private static readonly XLColor Pale = XLColor.FromHtml("#E7F3ED");
    private static readonly XLColor Ink = XLColor.FromHtml("#233B35");
    private static readonly XLColor Muted = XLColor.FromHtml("#536762");
    private static readonly XLColor Stripe = XLColor.FromHtml("#F3F7F5");
    private static readonly XLColor Line = XLColor.FromHtml("#DCE6E1");
    private static readonly XLColor White = XLColor.White;
    private const string NumberFormat = "#,##0.###############";
    private const int LastColumn = 6;
    private const int PanelStride = LastColumn + 1;

    public byte[] Generate(KpiReportData report, CancellationToken ct = default)
    {
        using var workbook = new XLWorkbook();
        workbook.Properties.Title = $"BADEA Strategic KPI Performance Report | {report.Year}";
        workbook.Properties.Author = "BADEA | KPI Monitor";
        var charts = new List<ReportChart>();
        var overview = workbook.Worksheets.Add("Overview");
        Setup(overview);
        Header(overview, report, "Strategic KPI Performance Report");
        var logo = Path.Combine(environment.WebRootPath, "images", "logo-en.png");
        if (File.Exists(logo))
        {
            using var image = File.OpenRead(logo);
            overview.AddPicture(image).MoveTo(overview.Cell(1, 6)).Scale(0.32);
        }

        Band(overview, 5, 1, LastColumn, "REPORT SCOPE", Dark, White, 11, 25);
        Note(overview, 6, report.Years.Count == 1
            ? "Active KPI year plans and active hierarchy / period records for the current year only."
            : $"Selected years: {string.Join(", ", report.Years)}. Historical active year plans may include currently inactive KPIs or hierarchy records.");
        Note(overview, 7, "Source: KPI Monitor Oracle database. Official stored annual and five-year targets, actuals, forecasts, budgets, statuses and KPI comments.");
        Note(overview, 8, "Blank cells mean no stored value. Zero is a stored zero. Units are displayed as stored; values are not rescaled.");
        Note(overview, 9, report.Years.Count == 1 && !report.IncludeGraphs
            ? "No performance calculations, charts, historical actuals or pending approval changes are included."
            : $"No performance calculations or pending approval changes. Charts: {(report.IncludeGraphs ? "included" : "not included")}. Historical data: selected years only.");
        Note(overview, 10, "English headings and status labels; original database names and comments are retained without translation.");
        Note(overview, 11, report.Years.Count == 1
            ? "Five-year targets are the stored year/value pairs from the newest active plan covering the reporting year."
            : "Five-year targets are stored year/value pairs from the newest active plan covering each displayed year. Hierarchy uses current database names.");
        Band(overview, 12, 1, LastColumn, "STORED STATUS LEGEND", Dark, White, 11, 25);
        var statusCodes = new[] { StatusCodes.Ok, StatusCodes.CatchingUp, StatusCodes.NeedsAttention, StatusCodes.DataMissing };
        for (var i = 0; i < statusCodes.Length; i++)
        {
            var row = 13 + i;
            var label = StatusPalette.Visual(StatusPalette.Canonicalize(statusCodes[i]));
            Band(overview, row, 1, LastColumn, label.Label, XLColor.FromHtml(label.Hex), label.Label == "Catching Up" ? Ink : White, 10, 23);
            overview.Range(row, 1, row, LastColumn).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }

        Band(overview, 18, 1, LastColumn, "PILLAR DIRECTORY", Dark, White, 11, 25);
        var indexRow = 19;
        var pillarNumber = 0;
        foreach (var pillarGroup in report.Entries.GroupBy(x => x.Pillar.PillarId))
        {
            ct.ThrowIfCancellationRequested();
            var pillar = pillarGroup.First().Pillar;
            var sheetName = $"Pillar {++pillarNumber}";
            var ws = workbook.Worksheets.Add(sheetName);
            var panelCount = pillarGroup.GroupBy(x => x.Kpi.KpiId).Max(g => g.Count());
            var sheetLastColumn = (panelCount - 1) * PanelStride + LastColumn;
            Setup(ws, panelCount);
            Header(ws, report, "Strategic KPI Performance Report", panelCount > 1 ? sheetLastColumn : 5);
            var title = WithCode(pillar.PillarCode, pillar.PillarName);
            Band(ws, 5, 1, sheetLastColumn, title, Dark, White, 15, 42);
            Band(ws, 6, 1, sheetLastColumn, "Back to overview", Pale, Dark, 10, 23);
            ws.Cell(6, 1).SetHyperlink(new XLHyperlink(overview.Cell(1, 1)));

            Band(overview, indexRow, 1, LastColumn, $"{sheetName}  |  {title}",
                indexRow % 2 == 0 ? White : Pale, Dark, 12, 36);
            overview.Cell(indexRow++, 1).SetHyperlink(new XLHyperlink(ws.Cell(1, 1)));

            var row = 8;
            foreach (var objectiveGroup in pillarGroup.GroupBy(x => x.Objective.ObjectiveId))
            {
                var objective = objectiveGroup.First().Objective;
                Band(ws, row++, 1, sheetLastColumn, $"OBJECTIVE  |  {WithCode(objective.ObjectiveCode, objective.ObjectiveName)}",
                    Pale, Dark, 12, 42);
                row++;
                foreach (var kpiGroup in objectiveGroup.GroupBy(x => x.Kpi.KpiId))
                {
                    ct.ThrowIfCancellationRequested();
                    var entries = kpiGroup.ToList();
                    var blockStart = row;
                    var blockEnd = row;
                    var compare = entries.Count > 1;
                    var factRows = entries.Max(e => Math.Max(1, e.Facts.Count));
                    for (var panel = 0; panel < entries.Count; panel++)
                    {
                        var panelRow = blockStart;
                        WriteKpi(ws, ref panelRow, entries[panel], report.Years.Count > 1,
                            1 + panel * PanelStride, compare ? factRows : 0);
                        blockEnd = Math.Max(blockEnd, panelRow);
                    }
                    row = blockEnd;
                    if (report.IncludeGraphs)
                    {
                        Band(ws, row++, 1, (entries.Count - 1) * PanelStride + LastColumn, "PERFORMANCE CHARTS", Pale, Dark, 10, 24);
                        var candidates = entries.Select(e => ReportChart.Create(ws.Name, e, entries, PeriodLabel)).ToList();
                        // Use a shared chart scale only when units match (not a performance calculation).
                        if (candidates.Count > 1 && !string.IsNullOrWhiteSpace(entries[0].Plan.Unit) && entries.Select(e => e.Plan.Unit).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
                        {
                            var values = candidates.SelectMany(c => c.Series).SelectMany(s => s.Values).Where(v => v.HasValue).Select(v => v.GetValueOrDefault()).Append(0m).ToList();
                            var min = values.Min(); var max = values.Max();
                            if (min < max)
                                candidates = candidates.Select(c => c with { Min = min < 0 ? min * 1.1m : 0m, Max = max > 0 ? max * 1.1m : 0m }).ToList();
                        }
                        const int chartRows = 19;
                        for (var panel = 0; panel < candidates.Count; panel++)
                        {
                            charts.Add(candidates[panel] with
                            {
                                StartRow = row - 1,
                                EndRow = row - 1 + chartRows,
                                StartColumn = panel * PanelStride,
                                EndColumn = panel * PanelStride + LastColumn
                            });
                        }
                        for (var r = 0; r < chartRows; r++) ws.Row(row + r).Height = 22;
                        row += chartRows + 1;
                    }
                }
                row++;
            }
        }

        if (pillarNumber == 0)
            Note(overview, indexRow, report.Years.Count == 1 ? "No active KPI year plans were found for this reporting year." : "No active KPI year plans were found for the selected years.");

        ct.ThrowIfCancellationRequested();
        using var output = new MemoryStream();
        workbook.SaveAs(output);
        return charts.Count == 0 ? output.ToArray() : ExcelReportCharts.Add(output.ToArray(), charts, ct);
    }

    private static void Setup(IXLWorksheet ws, int panelCount = 1)
    {
        ws.ShowGridLines = false;
        ws.ShowZeros = true;
        ws.RightToLeft = false;
        ws.Style.Font.FontName = "Calibri";
        ws.Style.Font.FontSize = 11;
        ws.Style.Font.FontColor = Ink;
        ws.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        ws.TabColor = Green;
        var widths = new double[] { 19, 19, 19, 19, 19, 25 };
        for (var panel = 0; panel < panelCount; panel++)
        {
            for (var i = 0; i < widths.Length; i++)
                ws.Column(panel * PanelStride + i + 1).Width = widths[i];
            if (panel < panelCount - 1) ws.Column(panel * PanelStride + LastColumn + 1).Width = 3;
        }
        ws.SheetView.FreezeRows(3);
        ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        ws.PageSetup.FitToPages(1, 0);
    }

    private static void Header(IXLWorksheet ws, KpiReportData report, string title, int headerLastColumn = 5)
    {
        Band(ws, 1, 1, headerLastColumn, "BADEA  /  STRATEGIC MONITORING", Dark, White, 12, 27);
        Band(ws, 2, 1, headerLastColumn, title, Dark, White, 20, 36);
        Band(ws, 3, 1, headerLastColumn,
            $"REPORTING YEAR  {report.Year}     |     Generated {report.GeneratedRiyadh.ToString("dd MMM yyyy HH:mm", CultureInfo.InvariantCulture)} Riyadh (UTC+03:00)",
            Green, White, 10, 24);
    }

    private static void WriteKpi(IXLWorksheet ws, ref int row, KpiReportEntry entry, bool showYear, int firstColumn, int alignedFactRows)
    {
        var plan = entry.Plan;
        var lastColumn = firstColumn + LastColumn - 1;
        Band(ws, row++, firstColumn, lastColumn, WithCode(entry.Kpi.KpiCode, entry.Kpi.KpiName) + (showYear ? $"  |  {entry.Year}" : ""), Dark, White, 12, 44);
        Pair(ws, row++, firstColumn, "Frequency", plan.Frequency, "Unit", plan.Unit);
        Pair(ws, row++, firstColumn, "Annual target", plan.AnnualTarget, "Annual budget", plan.AnnualBudget);
        Pair(ws, row++, firstColumn, "Priority", plan.Priority, "Target direction", plan.TargetDirection switch
        {
            1 => "Higher is better (1)",
            -1 => "Lower is better (-1)",
            _ => plan.TargetDirection.ToString(CultureInfo.InvariantCulture)
        });
        Pair(ws, row++, firstColumn, "Owner", Person(plan.Owner, plan.OwnerEmpId), "Editor", Person(plan.Editor, plan.EditorEmpId));
        Pair(ws, row++, firstColumn, "Editor 2", Person(plan.Editor2, plan.Editor2EmpId), "Year plan ID", plan.KpiYearPlanId.ToString(CultureInfo.InvariantCulture));
        ws.Range(row - 1, firstColumn + 4, row - 1, lastColumn).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        row++;

        WriteFiveYearTargets(ws, ref row, entry.FiveYearTarget, entry.Year, firstColumn, alignedFactRows > 0);
        row++;

        var headers = new[] { "Period", "Target", "Actual", "Forecast", "Budget", "Status" };
        var heading = ws.Range(row, firstColumn, row, lastColumn);
        heading.Style.Fill.BackgroundColor = Green;
        heading.Style.Font.FontColor = White;
        heading.Style.Font.Bold = true;
        heading.Style.Alignment.WrapText = true;
        heading.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        SetRowHeight(ws, row, 27);
        for (var i = 0; i < headers.Length; i++)
            Text(ws.Cell(row, firstColumn + i), headers[i]);
        row++;

        var factIndex = 0;
        foreach (var item in entry.Facts)
        {
            var fact = item.Fact;
            var range = ws.Range(row, firstColumn, row, lastColumn);
            range.Style.Fill.BackgroundColor = factIndex++ % 2 == 0 ? White : Stripe;
            range.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
            range.Style.Border.BottomBorderColor = Line;
            SetRowHeight(ws, row, 36);
            range.Style.Alignment.WrapText = true;
            range.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            Text(ws.Cell(row, firstColumn), PeriodLabel(item.Period));
            Number(ws.Cell(row, firstColumn + 1), fact.TargetValue);
            Number(ws.Cell(row, firstColumn + 2), fact.ActualValue);
            Number(ws.Cell(row, firstColumn + 3), fact.ForecastValue);
            Number(ws.Cell(row, firstColumn + 4), fact.Budget);
            ws.Cell(row, firstColumn + 2).Style.Font.Bold = true;
            var canonical = StatusPalette.Canonicalize(fact.StatusCode?.Trim());
            if (canonical.Length != 0)
            {
                var visual = StatusPalette.Visual(canonical);
                Text(ws.Cell(row, firstColumn + 5), visual.Label);
                ws.Cell(row, firstColumn + 5).Style.Fill.BackgroundColor = XLColor.FromHtml(visual.Hex);
                ws.Cell(row, firstColumn + 5).Style.Font.FontColor = canonical == "orange" ? Ink : White;
                ws.Cell(row, firstColumn + 5).Style.Font.Bold = true;
            }
            else if (!string.IsNullOrWhiteSpace(fact.StatusCode))
            {
                Text(ws.Cell(row, firstColumn + 5), "Unmapped status");
            }
            row++;
        }

        if (entry.Facts.Count == 0)
            Note(ws, row++, "No active periodic fact rows stored for this year plan.", firstColumn);

        // Pad the shorter fact table so comments and charts begin on shared rows.
        for (var i = Math.Max(1, entry.Facts.Count); i < alignedFactRows; i++)
            row++;

        row++;
        Band(ws, row++, firstColumn, lastColumn, "KPI COMMENT", Pale, Dark, 10, 22);
        if (string.IsNullOrEmpty(entry.Comment))
            Note(ws, row++, "No comment stored.", firstColumn);
        else
            foreach (var part in CommentParts(entry.Comment))
            {
                var height = Math.Min(400, Math.Max(32, 16 * (part.Length / 95 + part.Count(c => c == '\n') + part.Count(c => c == '\r') + 2)));
                Band(ws, row++, firstColumn, lastColumn, part, Stripe, Ink, 11, height, false);
            }
        row += 2;
    }

    private static void WriteFiveYearTargets(IXLWorksheet ws, ref int row, KpiFiveYearTarget? target, int year, int firstColumn, bool alignPanels)
    {
        var lastColumn = firstColumn + LastColumn - 1;
        Band(ws, row++, firstColumn, lastColumn, "FIVE-YEAR STRATEGIC TARGETS", Pale, Dark, 10, 24);
        if (target is null)
        {
            Note(ws, row++, "No active five-year target plan stored for this reporting year.", firstColumn);
            if (alignPanels) row++;
            return;
        }

        var years = new[] { target.Period1, target.Period2, target.Period3, target.Period4, target.Period5 };
        var values = new[] { target.Period1Value, target.Period2Value, target.Period3Value, target.Period4Value, target.Period5Value };
        Band(ws, row, firstColumn, firstColumn, "Year", Pale, Dark, 10, 26);
        Band(ws, row + 1, firstColumn, firstColumn, "Target", Pale, Dark, 10, 32);
        for (var i = 0; i < years.Length; i++)
        {
            var column = firstColumn + i + 1;
            var current = years[i] == year;
            var header = ws.Cell(row, column);
            if (years[i].HasValue) header.Value = years[i].GetValueOrDefault();
            header.Style.NumberFormat.Format = "0";
            header.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            header.Style.Fill.BackgroundColor = current ? Dark : Green;
            header.Style.Font.FontColor = White;
            header.Style.Font.Bold = true;

            var value = ws.Cell(row + 1, column);
            Number(value, values[i]);
            value.Style.Fill.BackgroundColor = current ? Pale : Stripe;
            value.Style.Font.Bold = true;
            value.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
            value.Style.Border.BottomBorderColor = Line;
        }
        row += 2;
    }

    private static void Pair(IXLWorksheet ws, int row, int firstColumn, string label1, object? value1, string label2, object? value2)
    {
        Band(ws, row, firstColumn, firstColumn, label1, Pale, Muted, 10, 34);
        Band(ws, row, firstColumn + 3, firstColumn + 3, label2, Pale, Muted, 10, 34);
        Field(ws, row, firstColumn + 1, firstColumn + 2, value1);
        Field(ws, row, firstColumn + 4, firstColumn + LastColumn - 1, value2);
    }

    private static void Field(IXLWorksheet ws, int row, int from, int to, object? value)
    {
        var range = ws.Range(row, from, row, to).Merge();
        range.Style.Fill.BackgroundColor = Stripe;
        range.Style.Alignment.WrapText = true;
        var cell = ws.Cell(row, from);
        switch (value)
        {
            case decimal number:
                Number(cell, number);
                range.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                break;
            case int integer:
                Number(cell, integer);
                range.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                break;
            case string text: Text(cell, text); break;
        }
    }

    private static void Band(IXLWorksheet ws, int row, int from, int to, string value,
        XLColor background, XLColor foreground, double size, double height, bool bold = true)
    {
        var range = ws.Range(row, from, row, to);
        if (from != to) range.Merge();
        range.Style.Fill.BackgroundColor = background;
        range.Style.Font.FontColor = foreground;
        range.Style.Font.FontSize = size;
        range.Style.Font.Bold = bold;
        range.Style.Alignment.WrapText = true;
        SetRowHeight(ws, row, height);
        Text(ws.Cell(row, from), value);
    }

    private static void SetRowHeight(IXLWorksheet ws, int row, double height)
        => ws.Row(row).Height = Math.Max(ws.Row(row).Height, height);

    private static void Note(IXLWorksheet ws, int row, string value, int firstColumn = 1)
        => Band(ws, row, firstColumn, firstColumn + LastColumn - 1, value, Stripe, Muted, 10, 30, false);

    private static void Text(IXLCell cell, string? value)
    {
        if (value is not null) cell.Value = value;
    }

    private static void Number(IXLCell cell, decimal? value)
    {
        if (value.HasValue) cell.Value = (double)value.Value;
        cell.Style.NumberFormat.Format = value.HasValue && decimal.Truncate(value.Value) == value.Value ? "#,##0" : NumberFormat;
        cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
    }

    private static string WithCode(string? code, string name)
        => string.IsNullOrWhiteSpace(code) ? name : $"{code}  —  {name}";

    private static string? Person(string? name, string? employeeId)
        => !string.IsNullOrWhiteSpace(name) ? name : employeeId;

    private static string PeriodLabel(DimPeriod period)
    {
        if (period.MonthNum is >= 1 and <= 12)
            return CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(period.MonthNum.Value);
        if (period.QuarterNum.HasValue) return $"Q{period.QuarterNum.Value}";
        if (period.MonthNum.HasValue) return $"Month {period.MonthNum.Value}";
        return period.Year.ToString(CultureInfo.InvariantCulture);
    }

    private static IEnumerable<string> CommentParts(string comment)
    {
        var start = 0;
        while (start < comment.Length)
        {
            var end = start;
            var breaks = 0;
            while (end < comment.Length && end - start < 600 && breaks < 10)
            {
                if (comment[end] is '\r' or '\n') breaks++;
                end++;
            }
            if (end < comment.Length && char.IsHighSurrogate(comment[end - 1]) && char.IsLowSurrogate(comment[end])) end++;
            if (end < comment.Length && comment[end - 1] == '\r' && comment[end] == '\n') end++;
            yield return comment[start..end];
            start = end;
        }
    }
}
