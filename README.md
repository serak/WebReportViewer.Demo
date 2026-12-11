# WebReportViewer demo

A demo and workbench for [WebReportViewer](https://github.com/OWNER/WebReportViewer), the
library that shows Crystal Reports (`.rpt`) in ASP.NET Core sites. Browse a folder of reports,
upload your own, and view them in the `<rpt-viewer>` component, rendered by the library's native
renderer (PDF, any OS, no Crystal runtime).

What it has:

- **A report library**: the `.rpt` files of a folder, shown as a folder tree with search.
- **Uploads**: the upload button or drag-and-drop onto the library puts a report in the
  `Uploads` folder and opens it.
- **The viewer**: pages, zoom, find, print, export, and the parameter form.
- **A Database panel** for reports that query their database: ODBC, IBM Db2, PostgreSQL,
  SQL Server, MySQL/MariaDB, Oracle or SQLite, each through its .NET provider.
- **An event log** of what the viewer reports, plus light and dark themes.

## Running it

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet run --project src/WebReportViewer.Demo                        # the native renderer (default)
dotnet run --project src/WebReportViewer.Demo --launch-profile fake  # a fake engine, for UI work
```

Open <http://localhost:5310>. In Visual Studio, open `WebReportViewer.Demo.slnx` and run: the
**native** profile is the default. The **fake** profile never reads the report files; it makes
a placeholder PDF that lists the request, for working on the page without a renderer.

**Your reports**: set `RPT_REPORTS` to a folder, or `Demo:ReportsPath` in `appsettings.json`
(default: the `Reports` folder of the app). Subfolders show as folders in the library.

```powershell
$env:RPT_REPORTS = 'C:\Reports'
dotnet run --project src/WebReportViewer.Demo
```

A report that was saved with its data shows that data. One that needs fresh rows runs its SQL
commands against its database: over ODBC with the data source it was designed with, or through
the provider and connection string chosen in the **Database** panel. Write the connection
string with `$Database`, `$UserId` and `$Password` where the report's database, its user and
the panel's password go, press **Test**, then **Use for reports**. The settings live in the
demo's memory only; the password never goes back to the browser.

Other settings (environment variables):

| Variable | Effect |
| --- | --- |
| `RPT_DATA` | A tab-separated file of rows (first line = field names) fed to every report instead of its data. |
| `RPT_DB_SERVER`, `RPT_DB_USER`, `RPT_DB_PASSWORD` | The database logon reports use for fresh data. |
| `RPT_FONTS` | More folders of TrueType fonts for the PDFs. |

## Uploads

Uploaded reports are saved in `<reports folder>/Uploads`. A name already in use gets ` (2)`,
` (3)`, and so on; nothing is overwritten. Only `.rpt` files (checked by their content, not
only the name) up to `Demo:MaxUploadMegabytes` (default 200) are accepted. Set
`Demo:AllowUploads` to `false` to turn uploads off.

**The demo is for your own machine or a trusted network.** Uploads and the Database panel are
not authenticated, and the panel opens connections to whatever it is given. It listens on
`localhost` only unless you change `applicationUrl`. Do not expose it to the internet as it is.

## Building against the library

By default the demo uses the `WebReportViewer.AspNetCore` package from nuget.org
(`WebReportViewerVersion` in `Directory.Build.props`). With a clone of the library next to this
repository, its packed packages are used first:

```
projects/
  WebReportViewer/        the library: dotnet pack WebReportViewer.slnx -c Release -o artifacts/packages
  WebReportViewer.Demo/   this repository
```

To work on both at once, build the demo against the library's source instead:

```powershell
dotnet run --project src/WebReportViewer.Demo -p:UseLibrarySource=true
```

Set `WebReportViewerRoot` (`-p:WebReportViewerRoot=D:\src\WebReportViewer\`) when the library
is somewhere else. NuGet caches a package by version: after packing the library again with the
same version, clear `webreportviewer.*` from the NuGet cache or use `UseLibrarySource`.

## Licence

[Mozilla Public License 2.0](LICENSE). Not affiliated with or endorsed by SAP; Crystal Reports
is a trademark of SAP SE.
