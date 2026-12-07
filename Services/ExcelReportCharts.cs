using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using KPIMonitor.Models;
using KPIMonitor.Models.ViewModels.Reporting;

namespace KPIMonitor.Services;

internal sealed record ReportSeries(string Name, string Color, bool Line, bool Dashed, decimal?[] Values);
internal sealed record ReportChart(string Sheet, string Title, string[] Labels, ReportSeries[] Series,
    int StartRow = 0, int EndRow = 0, decimal? Min = null, decimal? Max = null, int StartColumn = 0, int EndColumn = 6)
{
    public static ReportChart Create(string sheet, KpiReportEntry entry, IReadOnlyList<KpiReportEntry> selected, Func<DimPeriod, string> periodLabel)
    {
        var labels = entry.Facts.Select(x => periodLabel(x.Period)).ToList();
        var actual = entry.Facts.Select(x => x.Fact.ActualValue).ToList();
        var target = entry.Facts.Select(x => x.Fact.TargetValue).ToList();
        var forecast = entry.Facts.Select(x => x.Fact.ForecastValue).ToList();
        var yearTarget = Enumerable.Repeat<decimal?>(null, labels.Count).ToList();
        var yearActual = Enumerable.Repeat<decimal?>(null, labels.Count).ToList();
        if (entry.FiveYearTarget is { } fy)
        {
            var years = new[] { fy.Period1, fy.Period2, fy.Period3, fy.Period4, fy.Period5 };
            var values = new[] { fy.Period1Value, fy.Period2Value, fy.Period3Value, fy.Period4Value, fy.Period5Value };
            for (var i = 0; i < years.Length; i++)
            {
                if (years[i] is not int year) continue;
                // Platform convention: previous year's stored final actual, never forecast.
                // Limit historical actuals to selected years and matching units.
                var previous = selected.Where(e => e.Year == year && year < entry.Year &&
                    string.Equals(e.Plan.Unit, entry.Plan.Unit, StringComparison.OrdinalIgnoreCase)).ToList();
                decimal? finalActual = null;
                if (previous.Count == 1)
                {
                    var facts = previous[0].Facts;
                    var monthly = facts.Any(f => f.Period.MonthNum.HasValue);
                    finalActual = facts.LastOrDefault(f => monthly ? f.Period.MonthNum == 12 : f.Period.QuarterNum == 4)?.Fact.ActualValue;
                }
                if (!finalActual.HasValue && !values[i].HasValue) continue;
                labels.Add(year.ToString(CultureInfo.InvariantCulture));
                actual.Add(null); target.Add(null); forecast.Add(null);
                yearActual.Add(finalActual); yearTarget.Add(finalActual.HasValue ? null : values[i]);
            }
        }
        var title = string.IsNullOrWhiteSpace(entry.Plan.Unit)
            ? $"{entry.Year} — Performance"
            : $"{entry.Year} — Performance ({entry.Plan.Unit})";
        return new ReportChart(sheet, title, labels.ToArray(), new[]
        {
            new ReportSeries("Actual", "800080", false, false, actual.ToArray()),
            new ReportSeries("Target", "7A7A7A", true, false, target.ToArray()),
            new ReportSeries("Forecast", "FD7E14", true, true, forecast.ToArray()),
            new ReportSeries("Year target", "7A7A7A", false, false, yearTarget.ToArray()),
            new ReportSeries("Year actual", "800080", false, false, yearActual.ToArray())
        });
    }
}

// Add native Excel combination charts after ClosedXML has saved the workbook.
// No changes to ClosedXML or new package dependencies.
internal static class ExcelReportCharts
{
    private static readonly XNamespace C = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace D = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace T = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static XElement V(string name, object value) => new(C + name, new XAttribute("val", value));
    private static XElement E(string name, params object[] content) => new(C + name, content);
    private static XElement DE(string name, params object[] content) => new(D + name, content);
    private static XDocument Read(ZipArchive zip, string path)
    {
        using var stream = (zip.GetEntry(path) ?? throw new InvalidDataException(path)).Open();
        return XDocument.Load(stream);
    }
    private static void Write(ZipArchive zip, string path, XDocument doc)
    {
        zip.GetEntry(path)?.Delete();
        using var stream = zip.CreateEntry(path).Open();
        doc.Save(stream);
    }
    private static string Resolve(string source, string target) => new Uri(new Uri("https://xlsx.invalid/" + source), target).AbsolutePath.TrimStart('/');
    private static string RelsPath(string path) => path[..(path.LastIndexOf('/') + 1)] + "_rels/" + path[(path.LastIndexOf('/') + 1)..] + ".rels";
    private static XElement Relationship(string id, string type, string target) => new(P + "Relationship",
        new XAttribute("Id", id), new XAttribute("Type", R.NamespaceName + "/" + type), new XAttribute("Target", target));
    private static void Override(XDocument types, string path, string type) => types.Root!.Add(new XElement(T + "Override", new XAttribute("PartName", "/" + path), new XAttribute("ContentType", type)));

    public static byte[] Add(byte[] original, IReadOnlyList<ReportChart> charts, CancellationToken ct)
    {
        using var output = new MemoryStream();
        output.Write(original); output.Position = 0;
        using (var zip = new ZipArchive(output, ZipArchiveMode.Update, true))
        {
            var types = Read(zip, "[Content_Types].xml");
            var workbook = Read(zip, "xl/workbook.xml");
            var workbookRels = Read(zip, "xl/_rels/workbook.xml.rels");
            var number = 0; var drawingNumber = 0;
            foreach (var group in charts.GroupBy(c => c.Sheet))
            {
                ct.ThrowIfCancellationRequested();
                var sheet = workbook.Descendants(S + "sheet").Single(e => (string?)e.Attribute("name") == group.Key);
                var sheetRel = workbookRels.Root!.Elements(P + "Relationship").Single(e => (string?)e.Attribute("Id") == (string?)sheet.Attribute(R + "id"));
                var sheetPath = Resolve("xl/workbook.xml", (string)sheetRel.Attribute("Target")!);
                var sheetXml = Read(zip, sheetPath);
                // Pillar sheets have no drawings in V2 (logo is on Overview only).
                if (sheetXml.Root!.Element(S + "drawing") != null) throw new InvalidDataException("Unexpected existing drawing on " + group.Key);
                string drawingPath;
                do { drawingPath = $"xl/drawings/drawing{++drawingNumber}.xml"; } while (zip.GetEntry(drawingPath) != null);
                var drawing = new XElement(D + "wsDr", new XAttribute(XNamespace.Xmlns + "xdr", D), new XAttribute(XNamespace.Xmlns + "a", A));
                var drawingRels = new XElement(P + "Relationships");
                foreach (var chart in group)
                {
                    ct.ThrowIfCancellationRequested();
                    string chartPath;
                    do { chartPath = $"xl/charts/chart{++number}.xml"; } while (zip.GetEntry(chartPath) != null);
                    var id = "rId" + number;
                    Write(zip, chartPath, ChartXml(chart));
                    Override(types, chartPath, "application/vnd.openxmlformats-officedocument.drawingml.chart+xml");
                    drawingRels.Add(Relationship(id, "chart", "/" + chartPath));
                    drawing.Add(Anchor(chart, number, id));
                }
                Write(zip, drawingPath, new XDocument(drawing));
                Write(zip, RelsPath(drawingPath), new XDocument(drawingRels));
                Override(types, drawingPath, "application/vnd.openxmlformats-officedocument.drawing+xml");
                var relPath = RelsPath(sheetPath);
                var rels = zip.GetEntry(relPath) == null ? new XDocument(new XElement(P + "Relationships")) : Read(zip, relPath);
                var drawingId = "rIdKpiReportCharts";
                while (rels.Root!.Elements().Any(e => (string?)e.Attribute("Id") == drawingId)) drawingId += "X";
                rels.Root!.Add(Relationship(drawingId, "drawing", "/" + drawingPath));
                var element = new XElement(S + "drawing", new XAttribute(R + "id", drawingId));
                var afterDrawing = new HashSet<string> { "legacyDrawing", "legacyDrawingHF", "picture", "oleObjects", "controls", "webPublishItems", "tableParts", "extLst" };
                var next = sheetXml.Root!.Elements().FirstOrDefault(e => afterDrawing.Contains(e.Name.LocalName));
                if (next == null) sheetXml.Root!.Add(element); else next.AddBeforeSelf(element);
                Write(zip, relPath, rels); Write(zip, sheetPath, sheetXml);
            }
            Write(zip, "[Content_Types].xml", types);
        }
        return output.ToArray();
    }

    private static XElement Anchor(ReportChart chart, int id, string relId) => DE("twoCellAnchor",
        DE("from", DE("col", chart.StartColumn), DE("colOff", 0), DE("row", chart.StartRow), DE("rowOff", 0)),
        DE("to", DE("col", chart.EndColumn), DE("colOff", 0), DE("row", chart.EndRow), DE("rowOff", 0)),
        DE("graphicFrame", new XAttribute("macro", ""),
            DE("nvGraphicFramePr", DE("cNvPr", new XAttribute("id", id), new XAttribute("name", "KPI chart " + id)), DE("cNvGraphicFramePr")),
            DE("xfrm", new XElement(A + "off", new XAttribute("x", 0), new XAttribute("y", 0)), new XElement(A + "ext", new XAttribute("cx", 0), new XAttribute("cy", 0))),
            new XElement(A + "graphic", new XElement(A + "graphicData", new XAttribute("uri", C.NamespaceName), new XElement(C + "chart", new XAttribute(R + "id", relId))))),
        DE("clientData"));

    private static XElement Fill(string color) => new(A + "solidFill", new XElement(A + "srgbClr", new XAttribute("val", color)));
    private static XElement Series(ReportChart chart, ReportSeries series, int idx)
    {
        var ser = E("ser", V("idx", idx), V("order", idx), E("tx", E("v", series.Name)));
        if (series.Line)
        {
            var line = new XElement(A + "ln", new XAttribute("w", 38100), Fill(series.Color));
            if (series.Dashed) line.Add(new XElement(A + "prstDash", new XAttribute("val", "dash")));
            ser.Add(E("spPr", line), E("marker", V("symbol", "circle"), V("size", 8), E("spPr", Fill(series.Color), new XElement(A + "ln", new XAttribute("w", 12700), Fill("FFFFFF")))));
            ser.Add(DataLabels(series.Dashed ? "b" : "t", series.Dashed ? "A64A00" : "343434", 1100, true));
        }
        else ser.Add(E("spPr", Fill(series.Color)));
        ser.Add(E("cat", E("strLit", V("ptCount", chart.Labels.Length), chart.Labels.Select((label, i) => E("pt", new XAttribute("idx", i), E("v", label))))),
            E("val", E("numLit", E("formatCode", "General"), V("ptCount", series.Values.Length), series.Values.Select((value, i) => (value, i)).Where(x => x.value.HasValue).Select(x => E("pt", new XAttribute("idx", x.i), E("v", x.value.GetValueOrDefault().ToString(Inv)))))));
        if (series.Line) ser.Add(V("smooth", 1));
        return ser;
    }
    private static XElement TextProperties(string color, int size, bool bold) => E("txPr",
        new XElement(A + "bodyPr"), new XElement(A + "lstStyle"),
        new XElement(A + "p", new XElement(A + "pPr", new XElement(A + "defRPr",
            new XAttribute("sz", size), new XAttribute("b", bold ? 1 : 0), Fill(color))),
            new XElement(A + "endParaRPr", new XAttribute("lang", "en-US"))));

    private static XElement DataLabels(string position, string color, int size, bool whiteBackground = false) => E("dLbls",
        new XElement(C + "numFmt", new XAttribute("formatCode", "General"), new XAttribute("sourceLinked", 0)),
        whiteBackground ? E("spPr", Fill("FFFFFF"), new XElement(A + "ln", new XElement(A + "noFill"))) : null!,
        TextProperties(color, size, true), V("dLblPos", position),
        V("showLegendKey", 0), V("showVal", 1), V("showCatName", 0), V("showSerName", 0), V("showPercent", 0), V("showBubbleSize", 0));
    private static XDocument ChartXml(ReportChart chart)
    {
        const int catId = 100, valId = 101;
        var indexed = chart.Series.Select((series, i) => (series, i)).ToList();
        var bar = E("barChart", V("barDir", "col"), V("grouping", "stacked"), V("varyColors", 0),
            indexed.Where(x => !x.series.Line).Select(x => Series(chart, x.series, x.i)), DataLabels("ctr", "FFFFFF", 1200), V("gapWidth", 55), V("overlap", 100), V("axId", catId), V("axId", valId));
        var line = E("lineChart", V("grouping", "standard"), V("varyColors", 0), indexed.Where(x => x.series.Line).Select(x => Series(chart, x.series, x.i)), V("marker", 1), V("smooth", 1), V("axId", catId), V("axId", valId));
        var scaling = E("scaling", V("orientation", "minMax"));
        if (chart.Max.HasValue) scaling.Add(V("max", chart.Max.Value.ToString(Inv)));
        if (chart.Min.HasValue) scaling.Add(V("min", chart.Min.Value.ToString(Inv)));
        var cat = E("catAx", V("axId", catId), E("scaling", V("orientation", "minMax")), V("delete", 0), V("axPos", "b"), V("majorTickMark", "none"), V("minorTickMark", "none"), V("tickLblPos", "low"), TextProperties("343434", 1100, false), V("crossAx", valId), V("crosses", "autoZero"), V("auto", 1), V("lblAlgn", "ctr"), V("lblOffset", 100));
        var val = E("valAx", V("axId", valId), scaling, V("delete", 1), V("axPos", "l"), V("majorTickMark", "none"), V("minorTickMark", "none"), V("tickLblPos", "none"), V("crossAx", catId), V("crosses", "autoZero"), V("crossBetween", "between"));
        var title = E("title", E("tx", E("rich", new XElement(A + "bodyPr"), new XElement(A + "lstStyle"), new XElement(A + "p", new XElement(A + "r", new XElement(A + "rPr", new XAttribute("sz", 1500), new XAttribute("b", 1), Fill("173D35")), new XElement(A + "t", chart.Title))))), V("overlay", 0));
        return new XDocument(E("chartSpace", new XAttribute(XNamespace.Xmlns + "c", C), new XAttribute(XNamespace.Xmlns + "a", A), new XAttribute(XNamespace.Xmlns + "r", R),
            E("chart", title, E("plotArea", E("layout"), bar, line, cat, val), E("legend", V("legendPos", "t"), V("overlay", 0), TextProperties("343434", 1100, false)), V("plotVisOnly", 1), V("dispBlanksAs", "gap"), V("showDLblsOverMax", 0))));
    }
}
