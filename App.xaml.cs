using System.Text.Json;
using System.Windows;

namespace DeskHub;

public partial class App : Application
{
    static Mutex? single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Contains("--selftest")) { Shutdown(SelfTest() ? 0 : 1); return; }
        single = new Mutex(true, "DeskHub.single", out var first);
        if (!first) { Shutdown(); return; }
        new MainWindow().Show();
    }

    static bool SelfTest()
    {
        var t = TodoClient.Parse(JsonDocument.Parse("""
            {"id":"a","title":"x","status":"waitingOnOthers",
             "checklistItems":[{"id":"s","displayName":"y","isChecked":true}]}
            """).RootElement);
        var done = TodoClient.Parse(JsonDocument.Parse("""
            {"id":"b","title":"z","status":"completed","completedDateTime":{"dateTime":"2026-01-02T00:00:00","timeZone":"UTC"}}
            """).RootElement);
        return t.Column == 0 && t.Steps is [{ TaskId: "a", Done: true }]
            && done is { Column: 2, Steps.Count: 0, CompletedAt: "2026-01-02T00:00:00" }
            && Enumerable.Range(0, 3).All(c => new TodoTask("", "", TodoTask.StatusOf(c), "", []).Column == c);
    }
}
