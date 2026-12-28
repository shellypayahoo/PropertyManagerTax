using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PropertyManager.Core.Assistant;
using PropertyManager.Core.Configuration;
using PropertyManager.Core.Data;
using PropertyManager.Core.Email;
using PropertyManager.Core.Entities;
using PropertyManager.Core.Import;
using PropertyManager.Core.Services;
using PropertyManager.Core.Storage;
using PropertyManager.Web.Components;
using PropertyManager.Web.Configuration;
using PropertyManager.Web.Desktop;

// All amounts are US dollars, so format currency and dates as en-US regardless of the machine's locale.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = new CultureInfo("en-US");

// Installed copies (PC installer, Mac app) open the copy that's already running instead of starting a second one.
if (DesktopMode.IsOn && DesktopMode.HandOffToRunningCopy(args))
{
    return;
}

var builder = WebApplication.CreateBuilder(DesktopMode.IsOn
    // Started from a shortcut or the Dock, the working folder could be anywhere; the app's files are next to the program.
    ? new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory }
    : new WebApplicationOptions { Args = args });
FileLoggerProvider? fileLog = null;
if (DesktopMode.IsOn)
{
    // The owner's data lives in their own app-data folder, not next to the program (which may be read-only).
    Directory.CreateDirectory(DesktopMode.DataFolder);
    builder.Configuration.AddInMemoryCollection(DesktopMode.Settings());
    fileLog = new FileLoggerProvider(Path.Combine(DesktopMode.DataFolder, "logs"));
    builder.Logging.AddProvider(fileLog);
}

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// Blazor Server circuits are long-lived, so use a factory and create a short-lived DbContext per operation.
builder.Services.AddDbContextFactory<PropertyManagerDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("PropertyManager")));

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<ReportService>();
builder.Services.AddScoped<VendorService>();
builder.Services.AddScoped<ReceiptService>();
builder.Services.AddScoped<BusinessDocumentService>();
builder.Services.AddHttpClient<PropertyPhotoService>(c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddScoped<PropertyManager.Core.Reports.ProfitAndLossPdf>();
builder.Services.AddScoped<PropertyManager.Core.Reports.OperatingReports>();
builder.Services.AddScoped<PropertyManager.Core.Reports.Form1099Report>();
builder.Services.AddScoped<PropertyManager.Core.Reports.AccountantPacket>();
builder.Services.AddScoped<DashboardService>();
builder.Services.AddScoped<ImportService>();
builder.Services.AddScoped<StatementReconciliation>();
builder.Services.AddScoped<MortgageImportService>();
builder.Services.AddScoped<LeaseDocumentService>();
builder.Services.AddScoped<ExpenseSplitService>();
builder.Services.AddScoped<RecurringExpenseService>();
builder.Services.AddSingleton<PropertyManager.Core.Messaging.IImageConverter, PropertyManager.Core.Messaging.SipsImageConverter>();
builder.Services.AddSingleton<PropertyManager.Core.Documents.ITextRecognizer, PropertyManager.Core.Documents.MacTextRecognizer>();
builder.Services.AddScoped<PropertyManager.Core.Messaging.TextMessageImportService>();
builder.Services.AddScoped<PropertyManager.Core.Messaging.TextMessageSearch>();
builder.Services.AddScoped<PropertyManager.Core.Messaging.MessageRetentionService>();

// AI models for the Ask page. API keys belong in user secrets or environment variables (see README), not appsettings.json.
builder.Services.Configure<AssistantOptions>(builder.Configuration.GetSection(AssistantOptions.Section));

// appsettings.Local.json (not in git) holds an installation's own keys and settings; packaged installs use it in
// place of user secrets.
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

// Settings changed in the app (Settings page, first-run setup) override appsettings.json.
var secretProtector = new SecretProtector(builder.Configuration["DataProtection:KeysFolder"]);
builder.Services.AddSingleton(secretProtector);
builder.Configuration.AddDatabaseSettings(builder.Configuration.GetConnectionString("PropertyManager"), secretProtector);
builder.Services.AddScoped<SettingsService>();

if (DesktopMode.IsOn)
{
    // Only this computer, unless the owner turned on phone access (Settings → This computer); the access check below
    // then still lets in only Tailscale devices.
    var phoneAccess = builder.Configuration.GetValue<bool>("Desktop:PhoneAccess");
    builder.WebHost.UseUrls(phoneAccess ? $"http://0.0.0.0:{DesktopMode.Port}" : DesktopMode.LocalUrl);
    builder.Services.AddSingleton(new DesktopState(phoneAccess, fileLog!.LogPath));
}

// Which parts of the app are on, business rules, and the starting portfolio (see "Configuration" in the README).
builder.Services.Configure<FeatureOptions>(builder.Configuration.GetSection(FeatureOptions.Section));
builder.Services.Configure<BusinessOptions>(builder.Configuration.GetSection(BusinessOptions.Section));
builder.Services.Configure<ExpenseCheckOptions>(builder.Configuration.GetSection(ExpenseCheckOptions.Section));
builder.Services.Configure<SyncOptions>(builder.Configuration.GetSection(SyncOptions.Section));
var configurationProblems = ConfigurationCheck.Run(builder.Configuration);
builder.Services.AddSingleton(configurationProblems);
builder.Services.AddScoped<AssistantTools>();
builder.Services.AddScoped<AssistantActions>();
builder.Services.AddScoped<AssistantService>();
builder.Services.AddScoped<ExpenseFinder>();
builder.Services.AddHttpClient<ModelCatalog>();
builder.Services.AddScoped<ExpenseSuggestionService>();
builder.Services.AddSingleton<PropertyManager.Web.Agents.ExpenseAgent>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PropertyManager.Web.Agents.ExpenseAgent>());
builder.Services.Configure<AccessOptions>(builder.Configuration.GetSection(AccessOptions.Section));
builder.Services.Configure<BackupOptions>(builder.Configuration.GetSection(BackupOptions.Section));
builder.Services.AddSingleton<BackupService>();
builder.Services.AddSingleton<PropertyManager.Web.Agents.BackupAgent>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PropertyManager.Web.Agents.BackupAgent>());
builder.Services.AddSingleton<PropertyManager.Web.Agents.MailSyncAgent>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PropertyManager.Web.Agents.MailSyncAgent>());
builder.Services.AddSingleton<AskHistory>();

// Tenant emails from a Hotmail/Outlook.com folder, read-only through Microsoft Graph.
builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection(EmailOptions.Section));
builder.Services.AddSingleton<EmailSignIn>();
builder.Services.AddSingleton<IMailTokenProvider>(sp => sp.GetRequiredService<EmailSignIn>());
builder.Services.AddHttpClient<IMailSource, GraphMailSource>();
builder.Services.AddScoped<EmailSyncService>();
builder.Services.AddScoped<PropertyManager.Core.Calendar.CalendarSyncService>();
builder.Services.AddScoped<PropertyManager.Core.Calendar.CalendarEventService>();

// Uploaded documents live on disk; swap this registration for an Azure Blob implementation when hosting.
builder.Services.AddSingleton<IDocumentStorage>(new LocalDocumentStorage(
    Path.Combine(builder.Environment.ContentRootPath, builder.Configuration["DocumentStorage:LocalPath"] ?? "App_Data/documents")));

var app = builder.Build();

foreach (var problem in configurationProblems)
{
    if (problem.IsError)
    {
        app.Logger.LogError("Settings: {Problem}", problem.Message);
    }
    else
    {
        app.Logger.LogInformation("Settings: {Problem}", problem.Message);
    }
}

await using (var scope = app.Services.CreateAsyncScope())
{
    var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PropertyManagerDbContext>>();
    await using var db = await dbFactory.CreateDbContextAsync();
    await db.Database.MigrateAsync();
    // Pick up settings saved in the app now that the table surely exists.
    ((IConfigurationRoot)app.Configuration).Reload();
    // Dates and times follow the business's time zone (e.g. DC rentals run from a Mac on Mountain time).
    if (BusinessTimeZone.Apply(app.Configuration["Business:TimeZone"]) is { } zoneProblem)
    {
        app.Logger.LogWarning("Settings: {Problem}", zoneProblem);
    }
    // Only an empty database is set up; an existing portfolio is never changed.
    await DbSeeder.SeedAsync(db, app.Configuration.GetSection(SetupOptions.Section).Get<SetupOptions>()?.Properties ?? []);
    await scope.ServiceProvider.GetRequiredService<RecurringExpenseService>().GenerateDueAsync();
    // Documents uploaded before text reading existed are read once, so the Ask page can search them.
    await scope.ServiceProvider.GetRequiredService<LeaseDocumentService>().ReadMissingTextAsync();
}

// The app has no sign-in: unless Settings allows the local network, only this computer and the owner's Tailscale
// devices get in. Everything else (pages, files, the live connection) is refused before anything runs.
app.Use(async (context, next) =>
{
    var access = context.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<AccessOptions>>().CurrentValue;
    if (AccessPolicy.IsAllowed(context.Connection.RemoteIpAddress, access))
    {
        await next();
        return;
    }
    context.Response.StatusCode = StatusCodes.Status403Forbidden;
    context.Response.ContentType = "text/html; charset=utf-8";
    await context.Response.WriteAsync("""
        <!doctype html><meta name="viewport" content="width=device-width, initial-scale=1"><title>Not available</title>
        <body style="font-family: system-ui, sans-serif; max-width: 34rem; margin: 3rem auto; padding: 0 1rem; line-height: 1.5">
        <h1 style="font-size: 1.4rem">This device isn't allowed to open Property Manager</h1>
        <p>The app only answers the computer it runs on and devices on its owner's Tailscale network.</p>
        <p><strong>If it's yours:</strong> turn on Tailscale on this device, then open the app with the computer's Tailscale
        name (for example <code>http://your-mac-name:5220</code>) instead of this address.</p>
        <p>To let every device on your Wi-Fi in again, open the app on the computer itself and change
        <strong>Settings → Who can open the app</strong>.</p></body>
        """);
});

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.UseAntiforgery();

app.MapStaticAssets();

// Lease documents are uploaded with a regular browser form post rather than over the Blazor
// connection, which is more reliable for large files and across browsers (notably Safari).
app.MapPost("/leases/{id:int}/documents", async (int id, IFormFileCollection files, LeaseDocumentService documents, CancellationToken ct) =>
{
    var result = await documents.AddAsync(id, files.Select(f => (f.FileName, f.Length, (Func<Stream>)f.OpenReadStream)), ct);
    var query = $"uploaded={result.Saved}";
    if (files.Count == 0)
    {
        query += "&uploadError=" + Uri.EscapeDataString("Choose a file first.");
    }
    else if (result.Problems.Count > 0)
    {
        query += "&uploadError=" + Uri.EscapeDataString(string.Join(" ", result.Problems));
    }
    return Results.Redirect($"/leases/{id}?{query}#documents");
})
.WithMetadata(new RequestSizeLimitAttribute(LeaseDocumentService.MaxFileBytes * LeaseDocumentService.MaxFilesPerUpload))
.WithMetadata(new RequestFormLimitsAttribute { MultipartBodyLengthLimit = LeaseDocumentService.MaxFileBytes * LeaseDocumentService.MaxFilesPerUpload });

app.MapGet("/documents/{id:int}", async (int id, bool? download, IDbContextFactory<PropertyManagerDbContext> dbFactory,
    IDocumentStorage storage, HttpContext http, CancellationToken ct) =>
{
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var document = await db.LeaseDocuments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);
    var stream = document is null ? null : await storage.OpenReadAsync(document.StorageKey, ct);
    if (stream is null)
    {
        return Results.NotFound();
    }

    http.Response.Headers.XContentTypeOptions = "nosniff";
    return download == true
        ? Results.File(stream, document!.ContentType, document.FileName)
        : Results.File(stream, document!.ContentType);
});
// A calendar year, or any period with ?from=yyyy-MM-dd&to=yyyy-MM-dd.
app.MapGet("/reports/{year:int}/1099-vendors.csv", async (int year, decimal? threshold, PropertyManager.Core.Reports.Form1099Report report, CancellationToken ct) =>
    Results.File(await report.CsvAsync(year, threshold, ct), "text/csv", $"1099 vendors {year}.csv"));

// The year's books in one zip for the tax preparer. Built in a temporary file (receipts can add up), deleted once sent.
app.MapGet("/reports/{year:int}/accountant-packet.zip", async (int year, bool? checklist, PropertyManager.Core.Reports.AccountantPacket packet, HttpContext http, CancellationToken ct) =>
{
    var path = Path.Combine(Path.GetTempPath(), $"pm-packet-{Guid.NewGuid():N}.zip");
    var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
    try
    {
        await packet.WriteAsync(year, file, ct, includeChecklistFiles: checklist == true);
        file.Position = 0;
        http.Response.Headers.CacheControl = "no-store";
        return Results.File(file, "application/zip", checklist == true ? $"Tax handoff {year}.zip" : PropertyManager.Core.Reports.AccountantPacket.FileName(year));
    }
    catch (FileNotFoundException ex) when (checklist == true)
    {
        await file.DisposeAsync();
        return Results.Text(ex.Message, statusCode: StatusCodes.Status409Conflict);
    }
    catch
    {
        await file.DisposeAsync();
        throw;
    }
});

app.MapPost("/reports/{year:int}/checklist/{id:int}/upload", async (int year, int id, IFormFile file,
    IDbContextFactory<PropertyManagerDbContext> factory, IDocumentStorage storage, CancellationToken ct) =>
{
    await using var db = await factory.CreateDbContextAsync(ct);
    if (!await db.TaxChecklistItems.AnyAsync(i => i.Year == year && i.Id == id, ct)) return Results.NotFound();
    var name = Path.GetFileName(file.FileName.Replace('\\', '/'));
    var back = $"/reports?checklistYear={year}";
    if (!LeaseDocumentService.AllowedTypes.ContainsKey(Path.GetExtension(name)) || file.Length is <= 0 or > LeaseDocumentService.MaxFileBytes)
        return Results.Redirect(back + "&fileError=Choose+a+nonempty+PDF,+Word,+JPG,+PNG,+or+HEIC+file+up+to+25+MB.");
    await using var stream = file.OpenReadStream();
    var key = await storage.SaveAsync(stream, name, ct);
    try
    {
        db.TaxChecklistFiles.Add(new() { TaxChecklistItemId = id, FileName = name, StorageKey = key });
        await db.SaveChangesAsync(ct);
    }
    catch
    {
        await storage.DeleteAsync(key, CancellationToken.None);
        throw;
    }
    return Results.Redirect(back);
}).WithMetadata(new RequestSizeLimitAttribute(LeaseDocumentService.MaxFileBytes + 1024 * 1024));

app.MapGet("/checklist-files/{id:int}", async (int id, IDbContextFactory<PropertyManagerDbContext> factory,
    IDocumentStorage storage, HttpContext http, CancellationToken ct) =>
{
    await using var db = await factory.CreateDbContextAsync(ct);
    var file = await db.TaxChecklistFiles.FindAsync([id], ct);
    var stream = file is null ? null : await storage.OpenReadAsync(file.StorageKey, ct);
    http.Response.Headers.CacheControl = "no-store";
    return stream is null ? Results.NotFound() : Results.File(stream, "application/octet-stream", file!.FileName);
});

app.MapGet("/reports/{year:int}/profit-and-loss.pdf", async (int year, bool? detail, DateOnly? from, DateOnly? to, PropertyManager.Core.Reports.ProfitAndLossPdf pdf, CancellationToken ct) =>
{
    var period = from is { } f && to is { } t && f <= t
        ? new PropertyManager.Core.Reports.ReportPeriod(f, t)
        : PropertyManager.Core.Reports.ReportPeriod.Year(year);
    return Results.File(await pdf.CreateAsync(period, detail == true, ct), "application/pdf", PropertyManager.Core.Reports.ProfitAndLossPdf.FileName(period));
});

app.MapPost("/properties/{id:int}/photo", async (int id, IFormFileCollection files, PropertyPhotoService photos, CancellationToken ct) =>
{
    var query = "photo=updated";
    try
    {
        var file = files.FirstOrDefault() ?? throw new InvalidDataException("Choose a photo first.");
        await using var stream = file.OpenReadStream();
        await photos.SetFromUploadAsync(id, file.FileName, stream, ct);
    }
    catch (InvalidDataException ex)
    {
        query = "photoError=" + Uri.EscapeDataString(ex.Message);
    }
    return Results.Redirect($"/properties/{id}?{query}");
})
.WithMetadata(new RequestSizeLimitAttribute(PropertyPhotoService.MaxBytes + 1024 * 1024));

app.MapGet("/properties/{id:int}/photo", async (int id, IDbContextFactory<PropertyManagerDbContext> dbFactory, IDocumentStorage storage, HttpContext http, CancellationToken ct) =>
{
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var property = await db.Properties.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct);
    var stream = property?.PhotoKey is { } key ? await storage.OpenReadAsync(key, ct) : null;
    if (stream is null)
    {
        return Results.NotFound();
    }
    http.Response.Headers.XContentTypeOptions = "nosniff";
    http.Response.Headers.CacheControl = "no-cache";
    return Results.File(stream, property!.PhotoContentType ?? "image/jpeg");
});

app.MapPost("/expenses/{id:int}/receipts", async (int id, IFormFileCollection files, ReceiptService receipts, CancellationToken ct) =>
{
    var result = await receipts.AddAsync(id, files.Select(f => (f.FileName, f.Length, (Func<Stream>)f.OpenReadStream)), ct);
    var query = $"receiptsFor={id}&receiptsAdded={result.Saved}";
    if (result.Problems.Count > 0)
    {
        query += "&receiptError=" + Uri.EscapeDataString(string.Join(" ", result.Problems));
    }
    return Results.Redirect($"/expenses?{query}#expense-{id}");
})
.WithMetadata(new RequestSizeLimitAttribute(LeaseDocumentService.MaxFileBytes * LeaseDocumentService.MaxFilesPerUpload))
.WithMetadata(new RequestFormLimitsAttribute { MultipartBodyLengthLimit = LeaseDocumentService.MaxFileBytes * LeaseDocumentService.MaxFilesPerUpload });

// Business documents (Documents page), uploaded with a form post like lease documents.
app.MapPost("/business-documents", async (IFormCollection form, BusinessDocumentService documents, CancellationToken ct) =>
{
    var kind = Enum.TryParse<BusinessDocumentKind>(form["kind"], out var k) ? k : BusinessDocumentKind.Other;
    var propertyId = int.TryParse(form["propertyId"], out var p) ? p : (int?)null;
    var year = int.TryParse(form["year"], out var y) ? y : (int?)null;
    var info = new BusinessDocumentInfo(kind, form["description"], propertyId, year, form["keepFromAssistant"] == "true");
    var result = await documents.AddAsync(info, form.Files.Select(f => (f.FileName, f.Length, (Func<Stream>)f.OpenReadStream)), ct);
    var query = $"uploaded={result.Saved}";
    if (form.Files.Count == 0)
    {
        query += "&uploadError=" + Uri.EscapeDataString("Choose a file first.");
    }
    else if (result.Problems.Count > 0)
    {
        query += "&uploadError=" + Uri.EscapeDataString(string.Join(" ", result.Problems));
    }
    return Results.Redirect($"/documents?{query}");
})
.WithMetadata(new RequestSizeLimitAttribute(LeaseDocumentService.MaxFileBytes * LeaseDocumentService.MaxFilesPerUpload))
.WithMetadata(new RequestFormLimitsAttribute { MultipartBodyLengthLimit = LeaseDocumentService.MaxFileBytes * LeaseDocumentService.MaxFilesPerUpload });

// size: "thumb" (small JPEG), "preview" (JPEG up to 1600px), or omitted for the original file.
app.MapGet("/business-documents/{id:int}", async (int id, string? size, bool? download, IDbContextFactory<PropertyManagerDbContext> dbFactory,
    IDocumentStorage storage, HttpContext http, CancellationToken ct) =>
{
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var document = await db.BusinessDocuments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);
    var (key, type) = size switch
    {
        "thumb" when document?.ThumbnailKey is { } t => (t, "image/jpeg"),
        "preview" when document?.PreviewKey is { } v => (v, "image/jpeg"),
        _ => (document?.StorageKey, document?.ContentType),
    };
    var stream = key is null ? null : await storage.OpenReadAsync(key, ct);
    if (stream is null)
    {
        return Results.NotFound();
    }
    http.Response.Headers.XContentTypeOptions = "nosniff";
    return download == true
        ? Results.File(stream, document!.ContentType, document.FileName)
        : Results.File(stream, type ?? "application/octet-stream");
});

app.MapGet("/receipts/{id:int}", async (int id, string? size, IDbContextFactory<PropertyManagerDbContext> dbFactory,
    IDocumentStorage storage, HttpContext http, CancellationToken ct) =>
{
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var receipt = await db.ExpenseReceipts.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
    var (key, type) = size switch
    {
        "thumb" when receipt?.ThumbnailKey is { } k => (k, "image/jpeg"),
        "preview" when receipt?.PreviewKey is { } k => (k, "image/jpeg"),
        _ => (receipt?.StorageKey, receipt?.ContentType),
    };
    var stream = key is null ? null : await storage.OpenReadAsync(key, ct);
    if (stream is null)
    {
        return Results.NotFound();
    }
    http.Response.Headers.XContentTypeOptions = "nosniff";
    return Results.File(stream, type ?? "application/octet-stream");
});

// size: "thumb" (small JPEG), "preview" (JPEG up to 1600px), or omitted for the original file.
app.MapGet("/text-attachments/{id:int}", async (int id, string? size, bool? download, IDbContextFactory<PropertyManagerDbContext> dbFactory,
    IDocumentStorage storage, HttpContext http, CancellationToken ct) =>
{
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var attachment = await db.TextAttachments.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);
    var (key, type) = size switch
    {
        "thumb" when attachment?.ThumbnailKey is { } k => (k, "image/jpeg"),
        "preview" when attachment?.PreviewKey is { } k => (k, "image/jpeg"),
        _ => (attachment?.StorageKey, attachment?.ContentType),
    };
    var stream = key is null ? null : await storage.OpenReadAsync(key, ct);
    if (stream is null)
    {
        return Results.NotFound();
    }

    http.Response.Headers.XContentTypeOptions = "nosniff";
    http.Response.Headers.CacheControl = "private, max-age=86400";
    // Texted files can be anything. Only pictures, video, audio, and PDFs open in the browser; a web page or script
    // someone texted is downloaded instead, so it can never run as part of this app.
    return download == true || !SafeFiles.OpensInBrowser(type)
        ? Results.File(stream, "application/octet-stream", attachment!.FileName)
        : Results.File(stream, type!, enableRangeProcessing: true);
});

app.MapGet("/email-attachments/{id:int}", async (int id, bool? download, IDbContextFactory<PropertyManagerDbContext> dbFactory,
    IDocumentStorage storage, HttpContext http, CancellationToken ct) =>
{
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var attachment = await db.EmailAttachments.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);
    var stream = attachment is null ? null : await storage.OpenReadAsync(attachment.StorageKey, ct);
    if (stream is null)
    {
        return Results.NotFound();
    }

    http.Response.Headers.XContentTypeOptions = "nosniff";
    return download == true || !SafeFiles.OpensInBrowser(attachment!.ContentType)
        ? Results.File(stream, "application/octet-stream", attachment!.FileName)
        : Results.File(stream, attachment.ContentType);
});
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

if (DesktopMode.IsOn)
{
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        if (app.Services.GetRequiredService<DesktopState>().PhoneAccess)
        {
            DesktopMode.KeepAwake();
        }
        if (!args.Contains(DesktopMode.NoBrowserArgument))
        {
            DesktopMode.OpenBrowser(DesktopMode.LocalUrl);
        }
    });
}

app.Run();
