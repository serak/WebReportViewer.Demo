using System.Data;
using WebReportViewer;
using WebReportViewer.Testing;

var builder = WebApplication.CreateBuilder(args);

// The WebReportViewer demo: a workbench for the <rpt-viewer> component and the native renderer.
//   dotnet run                            the native renderer (RPT_NATIVE=1)
//   dotnet run --launch-profile fake      a fake engine and three made-up reports (one fails on
//                                         purpose), for working on the page
// RPT_REPORTS (or "Demo:ReportsPath") points at a folder of reports; RPT_DATA optionally names a
// tab-separated file of rows (first line = field names) that feeds every report instead of its
// saved data. RPT_DB_SERVER, RPT_DB_USER and RPT_DB_PASSWORD set the logon reports use to run
// their SQL commands (native: an ODBC data source named like the report's server, unless
// RPT_DB_SERVER names another). The page's Database panel picks another provider at run time:
// Db2, PostgreSQL, SQL Server, MySQL, Oracle or SQLite.
// Reports uploaded from the page go to the Uploads folder of the reports folder
// ("Demo:AllowUploads", "Demo:MaxUploadMegabytes").
bool native = Environment.GetEnvironmentVariable("RPT_NATIVE") == "1";
string reports = Path.GetFullPath(
    Environment.GetEnvironmentVariable("RPT_REPORTS") ?? builder.Configuration[native ? "Demo:ReportsPath" : "Demo:FakeReportsPath"] ?? (native ? "Reports" : "FakeReports"),
    builder.Environment.ContentRootPath);
bool uploadsAllowed = builder.Configuration.GetValue("Demo:AllowUploads", true);
long uploadLimit = Math.Max(1, builder.Configuration.GetValue("Demo:MaxUploadMegabytes", 200)) * 1024L * 1024;

// A whole report travels in one multipart body: let the form reader take one that large.
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options => options.MultipartBodyLengthLimit = uploadLimit + 1024 * 1024);
string? dataFile = Environment.GetEnvironmentVariable("RPT_DATA");
RptConnection? connection = Environment.GetEnvironmentVariable("RPT_DB_USER") is null && Environment.GetEnvironmentVariable("RPT_DB_SERVER") is null
    ? null
    : new RptConnection
    {
        Server = Environment.GetEnvironmentVariable("RPT_DB_SERVER"),
        UserId = Environment.GetEnvironmentVariable("RPT_DB_USER"),
        Password = Environment.GetEnvironmentVariable("RPT_DB_PASSWORD"),
    };

var engine = new FakeRptEngine
{
    PageCount = 12,
    Delay = TimeSpan.FromMilliseconds(400),
    InfoProvider = path => Path.GetFileNameWithoutExtension(path) switch
    {
        "Sales by Region" => DemoReports.SalesByRegion,
        "Broken" => throw new RptEngineException(RptErrorCodes.LoadFailed, "The report file could not be loaded.", "Simulated failure from the demo."),
        _ => new RptReportInfo { Title = "Inventory" },
    },
};

var database = new DemoDatabase();
if (native)
{
    builder.Services.AddNativeRptEngine(options => options.ConnectionFactory = database.Connect);
}
else
{
    builder.Services.AddSingleton<IRptEngine>(engine);
}

builder.Services.AddRptViewer(options =>
{
    options.ReportsPath = reports;
    options.Connection = connection;
    if (native)
    {
        options.ExportFormats = ["pdf"];
        options.OnReportRequested = context =>
        {
            if (context.Kind == RptRequestKind.Render && dataFile is not null)
            {
                context.SetDataSource(LoadTsv(dataFile));
            }

            return ValueTask.CompletedTask;
        };
    }
    else
    {
        options.OnReportRequested = context =>
        {
            // A value the server decides: the browser is never asked for it and cannot change it.
            context.Parameters["TenantId"] = 42;
            return ValueTask.CompletedTask;
        };
    }
});

var app = builder.Build();

// The workbench page: how the demo was started, the engine's status and the report library.
app.MapGet("/demo/info", () => new
{
    Mode = native ? "native" : "fake",
    Reports = Path.GetFullPath(reports),
    Data = dataFile,
    Database = connection is null ? null : $"{connection.UserId}@{connection.Server ?? "(the report's own)"}",
    Fonts = Environment.GetEnvironmentVariable("RPT_FONTS"),
    Uploads = uploadsAllowed,
    MaxUploadMegabytes = uploadLimit / (1024 * 1024),
});
// The Database panel. The demo listens on localhost only; these endpoints open connections
// to whatever the page asks for, which is the point of a test bench and nothing a site should copy.
app.MapGet("/demo/database", () => new
{
    Native = native,
    Active = database.Active is { } active
        ? new { Provider = active.ProviderId, active.ConnectionString, HasPassword = !string.IsNullOrEmpty(active.Password) }
        : null,
    Logon = connection is null ? null : new { connection.Server, connection.UserId, HasPassword = !string.IsNullOrEmpty(connection.Password) },
    Providers = DemoDatabase.Providers.Select(p => new { p.Id, p.Name, p.Example }),
});
app.MapPut("/demo/database", (DatabaseBody body) =>
{
    if (DemoDatabase.Find(body.Provider) is not { } provider || string.IsNullOrWhiteSpace(body.ConnectionString))
    {
        return Results.BadRequest(new { Error = "Choose a provider and enter a connection string." });
    }

    // No password in the request keeps the one already set.
    string? password = body.Password ?? database.Active?.Password;
    database.Active = new DemoDatabase.Settings(provider.Id, body.ConnectionString.Trim(), password);
    return Results.Ok(new { Provider = provider.Name });
});
app.MapDelete("/demo/database", () =>
{
    database.Active = null;
    return Results.NoContent();
});
app.MapPost("/demo/database/test", async (DatabaseBody body, CancellationToken cancellationToken) =>
{
    if (DemoDatabase.Find(body.Provider) is not { } provider || string.IsNullOrWhiteSpace(body.ConnectionString))
    {
        return Results.BadRequest(new { Error = "Choose a provider and enter a connection string." });
    }

    var settings = new DemoDatabase.Settings(provider.Id, body.ConnectionString.Trim(), body.Password ?? database.Active?.Password);
    return Results.Ok(await DemoDatabase.TestAsync(settings, ReportPath(body.Report), connection, cancellationToken));
});

app.MapGet("/demo/engine", (IRptEngine engine, CancellationToken cancellationToken) => engine.GetStatusAsync(cancellationToken));
app.MapGet("/demo/reports", () =>
    Directory.Exists(reports)
        ? Directory.EnumerateFiles(reports, "*.rpt", SearchOption.AllDirectories)
            .Select(path => new FileInfo(path))
            .Select(file => new
            {
                Name = Path.GetRelativePath(reports, file.FullName).Replace('\\', '/')[..^4],
                Size = file.Length,
                Modified = file.LastWriteTimeUtc,
            })
            .OrderBy(report => report.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray()
        : []);

// Upload a report into the Uploads folder of the library; the reply names it for the viewer.
// Not authenticated: the demo is for a trusted machine or network. The custom header makes a
// browser on another site ask first (a CORS preflight the demo never grants), so a page
// elsewhere cannot post files here.
app.MapPost("/demo/reports/upload", async (HttpContext http, CancellationToken cancellationToken) =>
{
    if (!uploadsAllowed)
    {
        return Results.NotFound(new { Error = "Uploads are turned off (Demo:AllowUploads)." });
    }

    if (http.Request.Headers["X-Demo-Upload"] != "1")
    {
        return Results.BadRequest(new { Error = "Upload from the demo page." });
    }

    long limitMegabytes = uploadLimit / (1024 * 1024);
    var tooLarge = Results.Json(new { Error = $"The file is larger than the demo accepts ({limitMegabytes} MB)." }, statusCode: StatusCodes.Status413PayloadTooLarge);
    if (http.Request.ContentLength > uploadLimit + 1024 * 1024)
    {
        return tooLarge;
    }

    if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
    {
        bodySize.MaxRequestBodySize = uploadLimit + 1024 * 1024;
    }

    IFormFile? file;
    try
    {
        file = http.Request.HasFormContentType ? (await http.Request.ReadFormAsync(cancellationToken)).Files.GetFile("file") : null;
    }
    catch (Exception ex) when (ex is BadHttpRequestException or InvalidDataException)
    {
        return tooLarge;
    }

    if (file is null || file.Length == 0)
    {
        return Results.BadRequest(new { Error = "Choose a .rpt file to upload." });
    }

    if (file.Length > uploadLimit)
    {
        return tooLarge;
    }

    if (!string.Equals(Path.GetExtension(file.FileName), ".rpt", StringComparison.OrdinalIgnoreCase))
    {
        return Results.BadRequest(new { Error = "Only Crystal Reports files (.rpt) can be uploaded." });
    }

    // Every .rpt is an OLE compound document: it starts with this signature.
    byte[] signature = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
    byte[] head = new byte[signature.Length];
    await using (Stream peek = file.OpenReadStream())
    {
        int read = await peek.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, cancellationToken);
        if (read < head.Length || !head.AsSpan().SequenceEqual(signature))
        {
            return Results.BadRequest(new { Error = "The file is not a Crystal Reports file." });
        }
    }

    string folder = Path.Combine(reports, "Uploads");
    Directory.CreateDirectory(folder);
    string stem = UploadName(file.FileName);
    for (int copy = 1; ; copy++)
    {
        string name = copy == 1 ? stem : $"{stem} ({copy})";
        string path = Path.Combine(folder, name + ".rpt");
        try
        {
            // CreateNew never replaces a report already there; a name in use moves on to the next.
            await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await using Stream source = file.OpenReadStream();
            await source.CopyToAsync(target, cancellationToken);
            app.Logger.LogInformation("Uploaded {Report} ({Bytes} bytes)", path, file.Length);
            return Results.Ok(new { Name = "Uploads/" + name });
        }
        catch (IOException) when (File.Exists(path) && copy < 1000)
        {
        }
    }
});

if (!native)
{
    // The fake engine's reports are placeholders in a folder of their own (never committed): the
    // engine only needs the files to exist, and real reports never see them.
    Directory.CreateDirectory(reports);
    foreach (string name in new[] { "Sales by Region", "Inventory", "Broken" })
    {
        string path = Path.Combine(reports, name + ".rpt");
        if (!File.Exists(path))
        {
            File.WriteAllText(path, "Placeholder for the fake engine.");
        }
    }
}

app.UseDefaultFiles();
app.UseStaticFiles();
app.MapRptViewer();
app.Run();

// A report of the library, by the name the page uses, or null when there is no such file.
string? ReportPath(string? name)
{
    if (string.IsNullOrWhiteSpace(name))
    {
        return null;
    }

    string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(reports)) + Path.DirectorySeparatorChar;
    string path = Path.GetFullPath(Path.Combine(root, name + ".rpt"));
    return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(path) ? path : null;
}

// The name an uploaded report is saved under: its file name without folders or extension, with
// characters no file name may hold replaced.
static string UploadName(string fileName)
{
    string stem = Path.GetFileNameWithoutExtension(Path.GetFileName(fileName.Replace('\\', '/')));
    char[] invalid = Path.GetInvalidFileNameChars();
    stem = new string(stem.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
    stem = stem.Length == 0 ? "report" : stem[..Math.Min(stem.Length, 120)];

    // Windows keeps these names for devices, with or without an extension.
    return System.Text.RegularExpressions.Regex.IsMatch(stem, @"^(CON|PRN|AUX|NUL|COM\d|LPT\d)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
        ? "_" + stem
        : stem;
}

// A tab-separated table with a header row becomes a one-table DataSet.
static DataSet LoadTsv(string path)
{
    string[] lines = File.ReadAllLines(path).Where(l => l.Length > 0).ToArray();
    string[] headers = lines[0].Split('\t');
    var table = new DataTable("Command");
    foreach (string header in headers)
    {
        table.Columns.Add(header.Trim('\uFEFF'), typeof(string));
    }

    foreach (string line in lines.Skip(1))
    {
        table.Rows.Add(line.Split('\t'));
    }

    var data = new DataSet();
    data.Tables.Add(table);
    return data;
}

internal sealed record DatabaseBody(string? Provider, string? ConnectionString, string? Password, string? Report);

internal static class DemoReports
{
    public static RptReportInfo SalesByRegion { get; } = new()
    {
        Title = "Sales by Region",
        Parameters =
        [
            new RptParameterInfo { Key = "Year", Name = "Year", Prompt = "Fiscal year", Type = "number" },
            new RptParameterInfo
            {
                Key = "Region", Name = "Region", Prompt = "Regions", Type = "string", Multiple = true, AllowCustomValues = false,
                DefaultValues =
                [
                    new RptParameterValue { Value = "N", Description = "North" },
                    new RptParameterValue { Value = "S", Description = "South" },
                    new RptParameterValue { Value = "E", Description = "East" },
                    new RptParameterValue { Value = "W", Description = "West" },
                ],
            },
            new RptParameterInfo { Key = "Period", Name = "Period", Prompt = "Order date", Type = "date", AllowDiscrete = false, AllowRange = true, Optional = true },
            new RptParameterInfo { Key = "Detail", Name = "Detail", Prompt = "Show detail rows", Type = "boolean", Optional = true },
            new RptParameterInfo { Key = "Customers", Name = "Customers", Prompt = "Customer codes", Type = "string", Multiple = true, Optional = true },
            new RptParameterInfo { Key = "TenantId", Name = "TenantId", Type = "number" },
            new RptParameterInfo { Key = "Pm-OrderId@Lines", Name = "Pm-OrderId", Subreport = "Lines", Linked = true },
        ],
    };
}
