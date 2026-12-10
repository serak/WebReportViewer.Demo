using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace WebReportViewer.Testing;

/// <summary>
/// An <see cref="IRptEngine"/> that needs no Crystal runtime: it "renders" a PDF listing the request
/// it was given. The demo uses it to work on the browser component without a renderer.
/// </summary>
public sealed class FakeRptEngine : IRptEngine
{
    /// <summary>Every export request received, in order.</summary>
    public ConcurrentQueue<RptExportRequest> Exports { get; } = new();

    /// <summary>Paths passed to <see cref="GetReportInfoAsync"/>, in order.</summary>
    public ConcurrentQueue<string> InfoRequests { get; } = new();

    /// <summary>Content of each DataSet XML file seen, captured before the caller deletes it.</summary>
    public ConcurrentQueue<string> DataSetXml { get; } = new();

    /// <summary>When set, every call throws this.</summary>
    public RptEngineException? Failure { get; set; }

    public int PageCount { get; set; } = 3;

    public TimeSpan Delay { get; set; } = TimeSpan.Zero;

    /// <summary>What every report looks like, unless <see cref="InfoProvider"/> says otherwise.</summary>
    public RptReportInfo Info { get; set; } = new() { Title = "Fake report" };

    /// <summary>Returns the report information for a report path.</summary>
    public Func<string, RptReportInfo>? InfoProvider { get; set; }

    public Task<RptEngineStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new RptEngineStatus { Available = Failure is null, RuntimeVersion = "fake", Is64BitWorker = true, Message = Failure?.Message });

    public Task<RptReportInfo> GetReportInfoAsync(string reportPath, CancellationToken cancellationToken = default)
    {
        InfoRequests.Enqueue(reportPath);
        if (Failure is not null)
        {
            throw Failure;
        }

        if (!File.Exists(reportPath))
        {
            throw new RptEngineException(RptErrorCodes.ReportNotFound, "Report file not found.");
        }

        return Task.FromResult(InfoFor(reportPath));
    }

    private RptReportInfo InfoFor(string reportPath) => InfoProvider?.Invoke(reportPath) ?? Info;

    public async Task ExportAsync(RptExportRequest request, string outputPath, CancellationToken cancellationToken = default)
    {
        Exports.Enqueue(request);
        foreach (RptDataSourceFile source in request.DataSources)
        {
            DataSetXml.Enqueue(await File.ReadAllTextAsync(source.XmlPath, cancellationToken));
        }

        await Task.Delay(Delay, cancellationToken);

        if (Failure is not null)
        {
            throw Failure;
        }

        // Like Crystal, refuse to run while a parameter that needs a value has none.
        string[] missing = InfoFor(request.ReportPath).Parameters
            .Where(p => p.InUse && !p.Linked && !p.Optional && !p.Nullable && !p.HasCurrentValue)
            .Where(p => !request.Parameters.TryGetValue(p.Key, out object? value) || value is null)
            .Select(p => p.Key)
            .ToArray();
        if (missing.Length > 0)
        {
            throw new RptEngineException(
                RptErrorCodes.MissingParameters,
                "The report needs parameter values that were not supplied.",
                "Missing: " + string.Join(", ", missing));
        }

        byte[] bytes = request.Format == RptExportFormat.Pdf
            ? MinimalPdf.Create(BuildPages(request))
            : Encoding.UTF8.GetBytes($"{request.Format} export of {Path.GetFileName(request.ReportPath)}\n{Describe(request)}");
        await File.WriteAllBytesAsync(outputPath, bytes, cancellationToken);
    }

    private List<IReadOnlyList<string>> BuildPages(RptExportRequest request)
    {
        var pages = new List<IReadOnlyList<string>>();
        for (int page = 1; page <= PageCount; page++)
        {
            var lines = new List<string>
            {
                $"{Path.GetFileNameWithoutExtension(request.ReportPath)} - page {page} of {PageCount}",
                "",
            };
            lines.AddRange(Describe(request).Split('\n'));
            lines.Add("");
            for (int row = 1; row <= 25; row++)
            {
                lines.Add($"Row {(page - 1) * 25 + row:000}   Lorem ipsum dolor sit amet   {row * page * 12.5:0.00}");
            }

            pages.Add(lines);
        }

        return pages;
    }

    private static string Describe(RptExportRequest request)
    {
        var text = new StringBuilder();
        text.Append("Refresh: ").Append(request.Refresh).Append('\n');
        text.Append("Connection: ").Append(request.Connection is null ? "(report default)" : $"{request.Connection.Server}/{request.Connection.Database} as {request.Connection.UserId}").Append('\n');
        text.Append("Data sets: ").Append(request.DataSources.Count).Append('\n');
        foreach ((string key, object? value) in request.Parameters.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            text.Append("Parameter ").Append(key).Append(" = ").Append(JsonSerializer.Serialize(value, JsonSerializerOptions.Web)).Append('\n');
        }

        return text.ToString().TrimEnd('\n');
    }
}
