using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace WcagAnalyzer.Tests.Api;

// Reproduces the production incident where a customer paid Stripe twice for the same
// domain within the 24h rate-limit window, but the webhook silently dropped the second
// paid request — the charge succeeded, nothing was ever created, zero trace anywhere.
// This verifies end-to-end, over real HTTP with a correctly signed Stripe webhook payload,
// that a paid retry for an already-rate-limited domain now actually creates a new analysis.
public class WebhookBypassesRateLimitTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string WebhookSecret = "whsec_test_secret_for_bypass_test";

    private readonly HttpClient _client;

    public WebhookBypassesRateLimitTests(CustomWebApplicationFactory factory)
    {
        var customFactory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Stripe:WebhookSecret"] = WebhookSecret
                })));

        _client = customFactory.CreateClient();
    }

    [Fact]
    public async Task PaidWebhookForRecentlyScannedDomain_ShouldCreateNewAnalysisInstead_OfBeingSilentlyDropped()
    {
        const string url = "https://ratelimit-bypass-test.com";
        const string email = "customer@example.com";

        // Step 1: an earlier (free or paid) request already analyzed this domain, consuming
        // the 24h rate-limit window — exactly the state the domain was in on the second
        // real-world checkout.
        var firstResponse = await _client.PostAsJsonAsync("/api/analysis", new { url, email });
        firstResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var firstBody = await firstResponse.Content.ReadFromJsonAsync<JsonElement>();
        var firstId = firstBody.GetProperty("id").GetString();

        // Sanity check: a second *free* request for the same domain is correctly blocked —
        // confirms the rate limiter is actually active for this domain before we test the bypass.
        var blockedResponse = await _client.PostAsJsonAsync("/api/analysis", new { url, email });
        blockedResponse.StatusCode.Should().Be((HttpStatusCode)429);

        // Step 2: customer pays again via Stripe for the same URL — simulate the resulting
        // checkout.session.completed webhook with a correctly signed payload.
        var payload = $$"""
            {
              "id": "evt_test_bypass",
              "object": "event",
              "api_version": "2026-03-25.dahlia",
              "created": 1700000000,
              "type": "checkout.session.completed",
              "data": {
                "object": {
                  "id": "cs_test_bypass",
                  "object": "checkout.session",
                  "metadata": {
                    "url": "{{url}}",
                    "email": "{{email}}",
                    "deepScan": "false"
                  }
                }
              }
            }
            """;

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhook")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Stripe-Signature", BuildSignatureHeader(payload, WebhookSecret));

        var webhookResponse = await _client.SendAsync(request);
        var webhookBody = await webhookResponse.Content.ReadAsStringAsync();
        webhookResponse.StatusCode.Should().Be(HttpStatusCode.OK, because: webhookBody);

        // Step 3: the paid retry must have created a NEW analysis — not been swallowed.
        var summaryResponse = await _client.GetAsync($"/api/analysis/summary?email={Uri.EscapeDataString(email)}");
        summaryResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var summary = await summaryResponse.Content.ReadFromJsonAsync<JsonElement>();
        var latestId = summary.GetProperty("id").GetString();

        latestId.Should().NotBe(firstId, "the webhook must create a second analysis for a paid retry, not silently drop it");
    }

    private static string BuildSignatureHeader(string payload, string secret)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signedPayload = $"{timestamp}.{payload}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var signature = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(signedPayload))).ToLowerInvariant();
        return $"t={timestamp},v1={signature}";
    }
}
