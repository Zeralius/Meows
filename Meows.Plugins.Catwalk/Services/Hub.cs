using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meows.Plugins.Catwalk.Services;

public enum QuestionKind
{
    /// <summary>A session ended on it and waits. It is answered in the session.</summary>
    Reply,
    Test,
    Decide,
    Do,
}

/// <summary>One thing an agent wants from a person.</summary>
public sealed record Question
{
    public long Id { get; init; }
    public string Project { get; init; } = "";
    public string ProjectPath { get; init; } = "";
    public QuestionKind Kind { get; init; }
    public string Title { get; init; } = "";
    public string? Detail { get; init; }

    /// <summary>The project's next step waits on it.</summary>
    public bool Blocks { get; init; }

    /// <summary>The document behind it, relative to the project.</summary>
    public string? File { get; init; }

    public DateTime Since { get; init; }
    public string? SessionId { get; init; }
    public string? SessionTitle { get; init; }
    public string? Link { get; init; }

    /// <summary>The same between two looks, for a question without a number too.</summary>
    [JsonIgnore]
    public string Key => SessionId is null ? $"a{Id}" : $"s{SessionId}";
}

public sealed record BoardProject
{
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public bool Paused { get; init; }
    public IReadOnlyList<Question> Asks { get; init; } = [];
}

public enum AnswerResult
{
    Sent,

    /// <summary>Settled or withdrawn since it was read.</summary>
    Gone,
    Failed,
}

/// <summary>
/// The Workload Hub on this machine: a separate program that keeps, among other things, what the
/// agents working on each project want from a person. It answers on 127.0.0.1 only. Not there is
/// an ordinary state, not an error.
/// </summary>
public sealed class Hub(HttpClient http, string address = Hub.DefaultAddress)
{
    public const string DefaultAddress = "http://127.0.0.1:47811/";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Every project and what it asks. Null when no hub answers.</summary>
    public async Task<IReadOnlyList<BoardProject>?> Board(CancellationToken token)
    {
        try
        {
            using var response = await http.GetAsync(address + "api/board", token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            var text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            return JsonSerializer.Deserialize<List<BoardProject>>(text, Json);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Takes a question off the board with what was answered, which is what the next agent reads.</summary>
    public Task<AnswerResult> Answer(long id, string answer, CancellationToken token) =>
        Post($"api/asks/{id}/settle" + (answer.Length > 0 ? "?answer=" + Uri.EscapeDataString(answer) : ""), token);

    /// <summary>Puts it back.</summary>
    public Task<AnswerResult> Reopen(long id, CancellationToken token) => Post($"api/asks/{id}/reopen", token);

    private async Task<AnswerResult> Post(string path, CancellationToken token)
    {
        try
        {
            using var response = await http.PostAsync(address + path, null, token).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? AnswerResult.Sent
                : response.StatusCode == HttpStatusCode.NotFound ? AnswerResult.Gone
                : AnswerResult.Failed;
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            return AnswerResult.Failed;
        }
    }
}
