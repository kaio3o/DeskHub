using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;

namespace DeskHub;

record TodoList(string Id, string Name, bool IsDefault);
record Step(string TaskId, string Id, string Name, bool Done);
record TodoTask(string Id, string Title, string Status, string CompletedAt, List<Step> Steps)
{
    // 0 待處理, 1 進行中, 2 已完成. waitingOnOthers / deferred show as 待處理 and are never rewritten unless moved.
    public int Column => Status switch { "completed" => 2, "inProgress" => 1, _ => 0 };
    public static string StatusOf(int column) => column switch { 2 => "completed", 1 => "inProgress", _ => "notStarted" };
    public bool CanGoBack => Column > 0;
    public bool CanGoForward => Column < 2;
}

// Microsoft To Do over Graph.
class TodoClient
{
    static readonly string[] Scopes = ["Tasks.ReadWrite"];
    const string Root = "https://graph.microsoft.com/v1.0/me/todo/lists";
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };
    readonly IPublicClientApplication app;

    TodoClient(IPublicClientApplication app) => this.app = app;

    public static async Task<TodoClient> Create(string clientId)
    {
        var app = PublicClientApplicationBuilder.Create(clientId)
            .WithAuthority(AadAuthorityAudience.AzureAdAndPersonalMicrosoftAccount)
            .WithRedirectUri("http://localhost")
            .Build();
        // Token cache is DPAPI-encrypted on Windows.
        var storage = new StorageCreationPropertiesBuilder("msal.cache", Settings.Dir).Build();
        (await MsalCacheHelper.CreateAsync(storage)).RegisterCache(app.UserTokenCache);
        return new TodoClient(app);
    }

    public async Task SignIn() => await app.AcquireTokenInteractive(Scopes).ExecuteAsync(
        new CancellationTokenSource(TimeSpan.FromMinutes(3)).Token);

    // Never opens a browser by itself: throws MsalUiRequiredException when the user must sign in.
    async Task<string> Token()
    {
        var account = (await app.GetAccountsAsync()).FirstOrDefault();
        return (await app.AcquireTokenSilent(Scopes, account).ExecuteAsync()).AccessToken;
    }

    async Task<JsonElement> Send(HttpMethod method, string url, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await Token());
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Microsoft To Do 回應 {(int)response.StatusCode} {response.ReasonPhrase}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    // shortcut: loads every page including old completed tasks, switch to delta query if a list gets slow.
    async Task<List<JsonElement>> GetAll(string url)
    {
        var items = new List<JsonElement>();
        for (string? next = url; next != null;)
        {
            var page = await Send(HttpMethod.Get, next);
            items.AddRange(page.GetProperty("value").EnumerateArray());
            next = page.TryGetProperty("@odata.nextLink", out var link) ? link.GetString() : null;
        }
        return items;
    }

    static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    public async Task<List<TodoList>> Lists() => (await GetAll(Root))
        .Select(l => new TodoList(Text(l, "id"), Text(l, "displayName"), Text(l, "wellknownListName") == "defaultList"))
        .ToList();

    public static TodoTask Parse(JsonElement t)
    {
        var id = Text(t, "id");
        var steps = t.TryGetProperty("checklistItems", out var items)
            ? items.EnumerateArray().Select(s => new Step(id, Text(s, "id"), Text(s, "displayName"),
                s.TryGetProperty("isChecked", out var c) && c.GetBoolean())).ToList()
            : [];
        var completedAt = t.TryGetProperty("completedDateTime", out var done) && done.ValueKind == JsonValueKind.Object
            ? Text(done, "dateTime") : "";
        return new TodoTask(id, Text(t, "title"), Text(t, "status"), completedAt, steps);
    }

    static string Tasks(string listId) => $"{Root}/{Uri.EscapeDataString(listId)}/tasks";
    static string TaskUrl(string listId, string taskId) => $"{Tasks(listId)}/{Uri.EscapeDataString(taskId)}";

    public async Task<List<TodoTask>> Load(string listId) =>
        (await GetAll(Tasks(listId) + "?$top=100&$expand=checklistItems")).Select(Parse).ToList();

    public Task Add(string listId, string title) => Send(HttpMethod.Post, Tasks(listId), new { title });

    // PATCH only the changed field so edits made on the phone are not overwritten.
    public Task SetStatus(string listId, string taskId, string status) =>
        Send(HttpMethod.Patch, TaskUrl(listId, taskId), new { status });

    public Task SetStep(string listId, Step step, bool isChecked) =>
        Send(HttpMethod.Patch, $"{TaskUrl(listId, step.TaskId)}/checklistItems/{Uri.EscapeDataString(step.Id)}", new { isChecked });
}
