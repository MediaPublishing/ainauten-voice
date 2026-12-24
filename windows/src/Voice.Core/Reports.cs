using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AInauten.Voice;

public sealed record ReportInput(string Description, string Contact);

/// <summary>
/// What the private inbox accepts from the Windows app: schema 2 of site/report-schema.mjs.
/// Never add error texts, paths or anything the user dictated.
/// </summary>
public sealed partial record FeedbackReport(string ReportID, string Version, string Build, string OsVersion, string Component, string Code, ReportInput UserInput)
{
    public const int MaximumDescriptionBytes = 2000, MaximumContactBytes = 254;
    // The preview shows umlauts as they are. Nothing here is ever placed into a web page.
    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [JsonPropertyOrder(-2)] public int Schema => 2;
    [JsonPropertyOrder(-1)] public string Platform => "windows";
    public string Architecture => "x86_64";
    public string[] Frames => [];
    public string[] Events => [];

    public static FeedbackReport Create(Version app, Version system, string component, string code, string description, string contact) =>
        new(NewId(), app.ToString(3), BuildOf(app), system.ToString(3), component, code, new(description.Trim(), contact.Trim()));
    public static string NewId() => Guid.NewGuid().ToString("D");
    /// <summary>The inbox knows released versions by version and number: 0.1.2 is 102.</summary>
    public static string BuildOf(Version version) => (version.Major * 10_000 + version.Minor * 100 + version.Build).ToString(System.Globalization.CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\A[^\s@]+@[^\s@]+\.[^\s@]+\z")] private static partial Regex Address();
    public static bool FitsDescription(string text) => Encoding.UTF8.GetByteCount(text.Trim()) <= MaximumDescriptionBytes;
    public static bool ValidContact(string text) => text.Trim() is var x && (x.Length == 0 || Encoding.UTF8.GetByteCount(x) <= MaximumContactBytes && Address().IsMatch(x));

    /// <summary>Exactly this text is shown in the preview, saved and sent.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Format);
}

/// <summary>Sends one report after the user pressed "Send". Nothing is sent automatically.</summary>
public sealed class FeedbackClient(HttpMessageHandler? handler = null)
{
    private const string Endpoint = "https://voice.ainauten.com/api/reports";
    private static readonly string[] States = ["received", "linked", "needs_review", "fixed"];

    /// <summary>Returns only when the inbox confirmed this report. Sending the same report again never creates a second one.</summary>
    public async Task SendAsync(FeedbackReport report, CancellationToken cancel)
    {
        using var client = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }, handler is null) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4096 };
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = new StringContent(report.ToJson(), Encoding.UTF8, "application/json") };
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("AInautenVoice", report.Version));
        HttpStatusCode status;
        var confirmed = false;
        try
        {
            using var response = await client.SendAsync(request, cancel);
            status = response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                using var receipt = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancel));
                var root = receipt.RootElement;
                confirmed = root.GetProperty("accepted").ValueKind == JsonValueKind.True && root.GetProperty("reportID").GetString() == report.ReportID && States.Contains(root.GetProperty("state").GetString());
            }
        }
        catch (Exception error) when (!cancel.IsCancellationRequested && error is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException) { throw Unconfirmed(); }
        if (confirmed) return;
        throw status switch
        {
            HttpStatusCode.TooManyRequests => new VoiceException("Von deinem Anschluss kamen heute schon mehrere Nachrichten. Versuche es morgen noch einmal oder speichere den Text lokal.",
                "Several messages already came from your connection today. Try again tomorrow or save the text locally."),
            HttpStatusCode.BadRequest => new VoiceException("Der Eingang nimmt Nachrichten aus dieser App-Version nicht an. Installiere das neueste Update und versuche es erneut.",
                "The inbox does not accept messages from this app version. Install the latest update and try again."),
            _ => Unconfirmed(),
        };
    }
    private static VoiceException Unconfirmed() => new("Der Empfang ist nicht bestätigt. Dein Text bleibt hier stehen. Prüfe dein Internet und sende noch einmal, doppelt kommt nichts an.",
        "Receipt is not confirmed. Your text stays here. Check your internet and send again, nothing arrives twice.");
}
