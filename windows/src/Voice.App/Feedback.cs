namespace AInauten.Voice.App;

/// <summary>The message being written, and the last failure of this session as a plain code. Nothing is stored on disk.</summary>
internal sealed class FeedbackModel(AppModel app, FeedbackClient? client = null)
{
    private readonly FeedbackClient client = client ?? new();
    private readonly Version version = System.Version.TryParse(app.Updates.Version.Split('-', '+')[0], out var x) && x.Build >= 0 ? x : typeof(FeedbackModel).Assembly.GetName().Version!;
    private (string Component, string Code)? failure;
    private string id = FeedbackReport.NewId();
    private CancellationTokenSource? sending;

    /// <summary>Rises when the text was cleared, so an open form empties its boxes.</summary>
    public int Generation { get; private set; }
    public bool Open { get; set; }
    public bool IsProblem { get; set; }
    public string Description { get; set; } = "";
    public string Contact { get; set; } = "";
    public string Result { get; private set; } = "";
    public bool Sending => sending is not null;

    /// <summary>Keeps only which part failed, never the error text.</summary>
    public void Remember(string component, string code) => failure = (component, code);

    public FeedbackReport Report
    {
        get
        {
            var (component, code) = !IsProblem ? ("app", "user_feedback") : failure ?? ("app", "user_reported");
            return FeedbackReport.Create(version, Environment.OSVersion.Version, component, code, Description, Contact) with { ReportID = id };
        }
    }
    public bool Complete => !string.IsNullOrWhiteSpace(Description) && Problem.Length == 0;
    public string Problem =>
        !FeedbackReport.FitsDescription(Description) ? L10n.T("Der Text ist zu lang. Kürze ihn auf etwa 2.000 Zeichen.", "The text is too long. Shorten it to about 2,000 characters.")
        : !FeedbackReport.ValidContact(Contact) ? L10n.T("Prüfe die E-Mail-Adresse oder lass das Feld leer.", "Check the email address or leave the field empty.") : "";

    /// <summary>Changed content is a new report. Unchanged content keeps its number, so a second try cannot arrive twice.</summary>
    public void Edited()
    {
        id = FeedbackReport.NewId();
        Result = "";
        app.Notify();
    }

    public async Task SendAsync()
    {
        if (Sending || !Complete) return;
        var report = Report;
        using var cancel = sending = new();
        Result = L10n.T("Wird gesendet …", "Sending …");
        app.Notify();
        try
        {
            await client.SendAsync(report, cancel.Token);
            if (cancel.IsCancellationRequested) return;
            Clear();
            Result = L10n.T($"Danke, deine Nachricht ist angekommen. Nummer für Rückfragen: {report.ReportID[..8]}", $"Thank you, your message has arrived. Reference number: {report.ReportID[..8]}");
        }
        catch (Exception error) { if (cancel.IsCancellationRequested) return; Result = L10n.Describe(error); }
        finally { if (sending == cancel) sending = null; app.Notify(); }
    }

    public void Cancel()
    {
        var started = Sending;
        sending?.Cancel();
        sending = null;
        Clear();
        Result = started ? L10n.T("Abgebrochen. Eine bereits gestartete Übertragung kann trotzdem angekommen sein.", "Cancelled. A transfer that had already started may still have arrived.") : "";
        app.Notify();
    }
    private void Clear()
    {
        id = FeedbackReport.NewId();
        Description = Contact = "";
        Generation++;
        IsProblem = Open = false;
    }
}
