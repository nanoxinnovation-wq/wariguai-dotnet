// Bibliothèque officielle Wariguai pour C# / .NET (6, 7, 8+). Zéro dépendance externe.
// Documentation : https://developpeur.wariguai.com/docs#sdk
//
// Payin (encaissement) :
//   var wariguai = new WariguaiClient(Environment.GetEnvironmentVariable("WARIGUAI_SECRET_KEY")!);
//   var paiement = await wariguai.CreatePaymentAsync(new { amount = 5000, reference = "CMD-1001", return_url = "https://monsite.bf/merci" });
//   var url = paiement.GetProperty("checkout_url").GetString();
//
// Payout (retrait / versement sortant) :
//   var retrait = await wariguai.CreatePayoutAsync(new { channel = "ORANGE_MONEY", number = "76123456", amount = 25000, reference = "VERS-01" });
//
// Webhook :
//   var evt = WariguaiWebhook.Verify(rawBody, Request.Headers["Wariguai-Signature"]!, webhookSecret);

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Wariguai;

public sealed class WariguaiException : Exception
{
    public int Status { get; }
    public string ErrorCode { get; }
    public string? Raw { get; }

    public WariguaiException(string message, int status = 0, string errorCode = "network_error", string? raw = null)
        : base(message)
    {
        Status = status;
        ErrorCode = errorCode;
        Raw = raw;
    }
}

public sealed class WariguaiClient : IDisposable
{
    public const string Version = "1.3.0";
    public const string DefaultBaseUrl = "https://api.wariguai.com/api/v1";

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _secretKey;
    private readonly string _baseUrl;

    public string Mode { get; }

    public WariguaiClient(string secretKey, string? baseUrl = null, HttpClient? httpClient = null)
    {
        if (string.IsNullOrEmpty(secretKey) || !Regex.IsMatch(secretKey, @"^sk_(test|live)_[0-9A-Za-z]{32}$"))
            throw new ArgumentException("Clé secrète Wariguai invalide : utilise sk_test_… ou sk_live_…", nameof(secretKey));

        _secretKey = secretKey;
        Mode = secretKey.StartsWith("sk_live_", StringComparison.Ordinal) ? "live" : "test";
        _baseUrl = (baseUrl ?? DefaultBaseUrl).TrimEnd('/');
        _ownsHttp = httpClient == null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
    }

    // ───── Payin (Paiements entrants) ─────

    public Task<JsonElement> CreatePaymentAsync(object payload, string? idempotencyKey = null, CancellationToken ct = default) =>
        RequestAsync(HttpMethod.Post, "/payments", payload, idempotencyKey, ct);

    public Task<JsonElement> GetPaymentAsync(string paymentId, CancellationToken ct = default) =>
        RequestAsync(HttpMethod.Get, $"/payments/{Uri.EscapeDataString(paymentId)}", null, null, ct);

    public Task<JsonElement> ListPaymentsAsync(Dictionary<string, string>? query = null, CancellationToken ct = default) =>
        RequestAsync(HttpMethod.Get, $"/payments{Qs(query)}", null, null, ct);

    public Task<JsonElement> CancelPaymentAsync(string paymentId, CancellationToken ct = default) =>
        RequestAsync(HttpMethod.Post, $"/payments/{Uri.EscapeDataString(paymentId)}/cancel", new { }, null, ct);

    public Task<JsonElement> SimulatePaymentAsync(string paymentId, string outcome = "succeeded", CancellationToken ct = default) =>
        RequestAsync(HttpMethod.Post, $"/payments/{Uri.EscapeDataString(paymentId)}/simulate", new { outcome }, null, ct);

    public async Task<bool> IsPaidAsync(string paymentId, CancellationToken ct = default)
    {
        var p = await GetPaymentAsync(paymentId, ct);
        return p.TryGetProperty("status", out var s) && s.GetString() == "succeeded";
    }

    // ───── Payout (Retraits / Versements sortants) ─────

    public Task<JsonElement> CreatePayoutAsync(object payload, string? idempotencyKey = null, CancellationToken ct = default) =>
        RequestAsync(HttpMethod.Post, "/payouts", payload, idempotencyKey, ct);

    public Task<JsonElement> GetPayoutAsync(string payoutId, CancellationToken ct = default) =>
        RequestAsync(HttpMethod.Get, $"/payouts/{Uri.EscapeDataString(payoutId)}", null, null, ct);

    public Task<JsonElement> ListPayoutsAsync(Dictionary<string, string>? query = null, CancellationToken ct = default) =>
        RequestAsync(HttpMethod.Get, $"/payouts{Qs(query)}", null, null, ct);

    // ───── Liens de paiement ─────

    public Task<JsonElement> CreateLinkAsync(object payload, CancellationToken ct = default) =>
        RequestAsync(HttpMethod.Post, "/links", payload, null, ct);

    public Task<JsonElement> GetLinkAsync(string linkId, CancellationToken ct = default) =>
        RequestAsync(HttpMethod.Get, $"/links/{Uri.EscapeDataString(linkId)}", null, null, ct);

    public Task<JsonElement> ListLinksAsync(Dictionary<string, string>? query = null, CancellationToken ct = default) =>
        RequestAsync(HttpMethod.Get, $"/links{Qs(query)}", null, null, ct);

    // ───── API SMS (format international +indicatif obligatoire) ─────

    public Task<JsonElement> SendSmsAsync(object payload, string? idempotencyKey = null, CancellationToken ct = default) =>
        RequestAsync(HttpMethod.Post, "/sms", payload, idempotencyKey, ct);

    public Task<JsonElement> GetSmsAsync(string smsId, CancellationToken ct = default) =>
        RequestAsync(HttpMethod.Get, $"/sms/{Uri.EscapeDataString(smsId)}", null, null, ct);

    public Task<JsonElement> GetSmsBalanceAsync(CancellationToken ct = default) =>
        RequestAsync(HttpMethod.Get, "/sms/balance", null, null, ct);

    // ───── Solde & Moyens de paiement ─────

    public Task<JsonElement> GetBalanceAsync(CancellationToken ct = default) =>
        RequestAsync(HttpMethod.Get, "/balance", null, null, ct);

    public Task<JsonElement> GetChannelsAsync(CancellationToken ct = default) =>
        RequestAsync(HttpMethod.Get, "/channels", null, null, ct);

    // ───── Requête HTTP ─────

    public async Task<JsonElement> RequestAsync(HttpMethod method, string path, object? body = null, string? idempotencyKey = null, CancellationToken ct = default)
    {
        var key = method == HttpMethod.Post ? (idempotencyKey ?? Guid.NewGuid().ToString("N")) : null;
        WariguaiException? lastError = null;

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            using var req = new HttpRequestMessage(method, _baseUrl + path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _secretKey);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.UserAgent.ParseAdd($"wariguai-dotnet/{Version}");

            if (method == HttpMethod.Post)
            {
                if (key != null) req.Headers.TryAddWithoutValidation("Idempotency-Key", key);
                var json = JsonSerializer.Serialize(body ?? new { });
                req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            try
            {
                using var res = await _http.SendAsync(req, ct);
                var text = await res.Content.ReadAsStringAsync(ct);
                if ((int)res.StatusCode >= 200 && (int)res.StatusCode < 300)
                {
                    using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
                    return doc.RootElement.Clone();
                }

                var msg = $"Erreur Wariguai {(int)res.StatusCode}";
                var code = "api_error";
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    if (doc.RootElement.TryGetProperty("error", out var err))
                    {
                        if (err.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg;
                        if (err.TryGetProperty("code", out var c)) code = c.GetString() ?? code;
                    }
                }
                catch { /* réponse non JSON */ }

                lastError = new WariguaiException(msg, (int)res.StatusCode, code, text);
                if ((int)res.StatusCode < 500 || attempt == 2) throw lastError;
            }
            catch (WariguaiException) { throw; }
            catch (Exception ex)
            {
                lastError = new WariguaiException($"Wariguai injoignable : {ex.Message}");
                if (attempt == 2) throw lastError;
            }

            await Task.Delay(800, ct);
        }

        throw lastError!;
    }

    private static string Qs(Dictionary<string, string>? query)
    {
        if (query == null || query.Count == 0) return "";
        var parts = new List<string>();
        foreach (var kv in query)
            if (!string.IsNullOrEmpty(kv.Value))
                parts.Add($"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}");
        return parts.Count > 0 ? "?" + string.Join("&", parts) : "";
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}

public static class WariguaiWebhook
{
    public static JsonElement Verify(string rawPayload, string signatureHeader, string secret, int toleranceSeconds = 300)
    {
        if (string.IsNullOrEmpty(secret))
            throw new WariguaiException("Secret du webhook manquant (whsec_…)", 0, "missing_secret");

        var parts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in (signatureHeader ?? "").Split(','))
        {
            var idx = item.IndexOf('=');
            if (idx > 0) parts[item[..idx].Trim()] = item[(idx + 1)..].Trim();
        }

        if (!long.TryParse(parts.GetValueOrDefault("t"), out var ts) || !parts.TryGetValue("v1", out var given) || string.IsNullOrEmpty(given))
            throw new WariguaiException("En-tête Wariguai-Signature absent ou mal formé", 400, "invalid_signature");

        if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ts) > toleranceSeconds)
            throw new WariguaiException("Webhook trop ancien (horodatage dépassé)", 400, "timestamp_too_old");

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var expected = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{ts}.{rawPayload}"))).ToLowerInvariant();
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(given)))
            throw new WariguaiException("Signature du webhook invalide", 400, "invalid_signature");

        using var doc = JsonDocument.Parse(rawPayload);
        return doc.RootElement.Clone();
    }
}
