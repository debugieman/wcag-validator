using MediatR;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using WcagAnalyzer.Application.Features.Analysis.Commands;
using WcagAnalyzer.Application.Features.Analysis.Queries;
using WcagAnalyzer.Application.Services;
using WcagAnalyzer.Domain.Repositories;
using WcagAnalyzer.Infrastructure.Data;
using Resend;
using WcagAnalyzer.Infrastructure.Repositories;
using WcagAnalyzer.Infrastructure.Services;
using Stripe;
using Stripe.Checkout;

var builder = WebApplication.CreateBuilder(args);

// Database
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("DefaultConnection")));

// Repositories
builder.Services.AddScoped<IAnalysisRepository, AnalysisRepository>();

// Rate limiting
builder.Services.AddScoped<IRateLimiter, AnalysisRateLimiter>();

// Background processing
builder.Services.AddSingleton<IAnalysisQueue, AnalysisQueue>();
builder.Services.AddSingleton<PlaywrightBrowserManager>();
builder.Services.AddScoped<IAccessibilityAnalyzer, PlaywrightAccessibilityAnalyzer>();
builder.Services.AddScoped<IAnalysisProcessor, AnalysisProcessor>();
builder.Services.AddHostedService<AnalysisBackgroundService>();

// PDF report
builder.Services.AddScoped<IPdfReportGenerator, PdfReportGenerator>();

// Email
builder.Services.AddHttpClient();
builder.Services.Configure<ResendClientOptions>(options =>
    options.ApiToken = builder.Configuration["Resend:ApiKey"] ?? string.Empty);
builder.Services.AddTransient<IResend, ResendClient>();
builder.Services.AddScoped<IEmailSender, ResendEmailSender>();

// MediatR
builder.Services.AddMediatR(cfg =>
    cfg.RegisterServicesFromAssembly(typeof(WcagAnalyzer.Application.AssemblyMarker).Assembly));

// CORS — origins from config (App:CorsOrigins), fallback to localhost for dev
var corsOrigins = builder.Configuration["App:CorsOrigins"]
    ?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    ?? ["http://localhost:4200", "http://localhost"];

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.WithOrigins(corsOrigins)
              .AllowAnyHeader()
              .AllowAnyMethod();
    });
});

// Forwarded headers (nginx proxy support)
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

// OpenAPI / Swagger
builder.Services.AddOpenApi();

// Stripe
StripeConfiguration.ApiKey = builder.Configuration["Stripe:SecretKey"];
builder.Services.AddScoped<IStripeCheckoutSessionService, StripeCheckoutSessionService>();

var app = builder.Build();

// Apply pending migrations on startup
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.Migrate();
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// Behind nginx reverse proxy — trust forwarded headers, skip internal HTTPS redirect.
// Also skipped in Development so locally forwarded webhooks (e.g. via ngrok) aren't redirected.
app.UseForwardedHeaders();
if (!app.Configuration.GetValue<bool>("App:BehindProxy") && !app.Environment.IsDevelopment())
    app.UseHttpsRedirection();

app.UseCors();

// Test endpoint
app.MapGet("/api/health", () => new
{
    Status = "OK",
    Timestamp = DateTime.UtcNow,
    Application = "WcagAnalyzer API"
});

// Stripe checkout — creates a Checkout Session and returns the redirect URL
app.MapPost("/api/checkout", async (CheckoutRequest req, IConfiguration config, IStripeCheckoutSessionService checkoutSessionService) =>
{
    var baseUrl = config["App:BaseUrl"] ?? "http://localhost:4200";
    var productName = req.DeepScan
        ? "WCAG Deep Scan — Accessibility Report"
        : "WCAG Quick Check — Accessibility Report";
    var productDesc = req.DeepScan
        ? "Full analysis of your main page plus up to 5 subpages"
        : "Single page accessibility analysis";

    var options = new SessionCreateOptions
    {
        LineItems =
        [
            new SessionLineItemOptions
            {
                PriceData = new SessionLineItemPriceDataOptions
                {
                    Currency = "usd",
                    UnitAmount = req.DeepScan ? 999L : 499L,
                    ProductData = new SessionLineItemPriceDataProductDataOptions
                    {
                        Name = productName,
                        Description = productDesc
                    }
                },
                Quantity = 1
            }
        ],
        Mode = "payment",
        CustomerEmail = req.Email,
        BillingAddressCollection = "required",
        TaxIdCollection = new SessionTaxIdCollectionOptions { Enabled = true },
        InvoiceCreation = new SessionInvoiceCreationOptions { Enabled = true },
        Metadata = new Dictionary<string, string>
        {
            ["url"]      = req.Url,
            ["email"]    = req.Email,
            ["deepScan"] = req.DeepScan.ToString()
        },
        SuccessUrl = $"{baseUrl}/success?email={Uri.EscapeDataString(req.Email)}",
        CancelUrl  = $"{baseUrl}/#analyzer"
    };

    var session = await checkoutSessionService.CreateAsync(options);

    return Results.Ok(new { url = session.Url });
});

// Stripe webhook — triggers analysis after successful payment
app.MapPost("/api/webhook", async (HttpRequest request, IMediator mediator, IConfiguration config, ILogger<Program> logger, CancellationToken cancellationToken) =>
{
    var body = await new StreamReader(request.Body).ReadToEndAsync();
    var webhookSecret = config["Stripe:WebhookSecret"] ?? "";
    var signature = request.Headers["Stripe-Signature"].ToString();

    if (string.IsNullOrEmpty(signature))
        return Results.BadRequest();

    Event stripeEvent;
    try
    {
        stripeEvent = EventUtility.ConstructEvent(body, signature, webhookSecret);
    }
    catch (Exception ex) when (ex is StripeException || ex is ArgumentException)
    {
        return Results.BadRequest();
    }

    if (stripeEvent.Type == EventTypes.CheckoutSessionCompleted)
    {
        var session = stripeEvent.Data.Object as Session;
        if (session?.Metadata is not null &&
            session.Metadata.TryGetValue("url", out var url) &&
            session.Metadata.TryGetValue("email", out var email))
        {
            bool.TryParse(session.Metadata.GetValueOrDefault("deepScan", "false"), out var deepScan);

            // BypassRateLimit: true — the customer already paid via Stripe for this specific
            // checkout session, so the free-tier "same domain in the last 24h" cooldown must
            // never block it. Blocking a paid retry here previously meant the charge succeeded
            // on Stripe's side while nothing was created on ours — silently losing the customer's
            // money with zero trace in logs or the database.
            var result = await mediator.Send(new CreateAnalysisCommand(url, email, deepScan, BypassRateLimit: true), cancellationToken);

            if (result.IsRateLimited)
            {
                // Should be unreachable given BypassRateLimit: true above — logged defensively
                // so a paid webhook can never again fail to create an analysis in total silence.
                logger.LogCritical(
                    "Paid checkout session {SessionId} for {Email} ({Url}) was rate-limited despite BypassRateLimit — no analysis was created.",
                    session.Id, email, url);
            }
        }
        else
        {
            logger.LogCritical(
                "Paid checkout session {SessionId} completed but had no url/email metadata — no analysis was created.",
                session?.Id);
        }
    }

    return Results.Ok();
});

// Analysis endpoints
app.MapPost("/api/analysis", async (CreateAnalysisRequest req, IMediator mediator, CancellationToken cancellationToken) =>
{
    // Bound from a request-only DTO (not CreateAnalysisCommand directly) so a caller can
    // never set BypassRateLimit — that flag exists solely for the Stripe webhook's
    // already-paid retries, never for this free-form public endpoint.
    var command = new CreateAnalysisCommand(req.Url, req.Email, req.DeepScan);
    var result = await mediator.Send(command, cancellationToken);
    if (result.IsRateLimited)
    {
        return Results.Problem(
            detail: "This domain was already analyzed in the last 24 hours.",
            statusCode: 429);
    }

    return Results.Created($"/api/analysis/{result.Id}", new
    {
        result.Id,
        result.Url,
        result.Email,
        result.Status,
        result.CreatedAt
    });
});

app.MapGet("/api/analysis/{id:guid}", async (Guid id, IMediator mediator, CancellationToken cancellationToken) =>
{
    var result = await mediator.Send(new GetAnalysisByIdQuery(id), cancellationToken);
    if (result is null)
        return Results.NotFound(new { Message = "Analysis not found" });

    return Results.Ok(result);
});

app.MapGet("/api/analysis/summary", async (string email, IMediator mediator, CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(email))
        return Results.BadRequest();

    var result = await mediator.Send(new GetAnalysisSummaryByEmailQuery(email), cancellationToken);
    if (result is null)
        return Results.NotFound();

    return Results.Ok(result);
});

app.MapGet("/api/analysis/{id:guid}/report", async (Guid id, IMediator mediator, IPdfReportGenerator pdfGenerator, CancellationToken cancellationToken) =>
{
    var result = await mediator.Send(new GetAnalysisByIdQuery(id), cancellationToken);
    if (result is null)
        return Results.NotFound(new { Message = "Analysis not found" });

    var hasResults = result.Results.Any();
    if (result.Status != "Completed" && !(result.Status == "Failed" && hasResults))
        return Results.Problem(detail: "Analysis is not completed yet.", statusCode: 409);

    var pdfBytes = pdfGenerator.Generate(result);
    var filename = $"wcag-report-{id}.pdf";
    return Results.File(pdfBytes, "application/pdf", filename);
});

app.Run();

public record CheckoutRequest(string Url, string Email, bool DeepScan);
public record CreateAnalysisRequest(string Url, string Email, bool DeepScan);

public interface IStripeCheckoutSessionService
{
    Task<Session> CreateAsync(SessionCreateOptions options, CancellationToken cancellationToken = default);
}

public class StripeCheckoutSessionService : IStripeCheckoutSessionService
{
    public Task<Session> CreateAsync(SessionCreateOptions options, CancellationToken cancellationToken = default) =>
        new SessionService().CreateAsync(options, cancellationToken: cancellationToken);
}

public partial class Program { }
