using BSpeak.Host;

namespace BSpeak.Cli.Ui;

/// <summary>
/// Routes the human entry points: bare <c>bspeak</c> (the welcome), <c>bspeak help [command]</c>, and
/// <c>--help</c> anywhere. Returns null when the command line is something else.
/// </summary>
public static class HelpCommand
{
    public static async Task<int?> TryRunAsync(Args args)
    {
        var first = args.Positional.Count > 0 ? args.Positional[0] : null;
        if (first is null && args.Has("version")) return null;

        if (first is "help" or "-h" || args.Has("help"))
        {
            var topic = first is "help" or "-h" ? args.Positional.ElementAtOrDefault(1) : first;
            if (topic is null)
            {
                Print(Help.Root(Term.Out, Updates.CurrentVersion, Random.Shared.Next()));
                return ExitCodes.Ok;
            }
            if (Help.Find(topic) is not { } doc) throw new UsageException($"No command called '{topic}'.");
            Print(Help.Page(doc, Term.Out));
            return ExitCodes.Ok;
        }

        if (first is not null) return null;
        RoomSummary room;
        try
        {
            HostClient.Target = Cli.TargetOf(args);
            room = await RoomSummary.FetchAsync();
        }
        catch (UsageException) { room = new RoomSummary(false); }
        var news = Term.Out.Live ? UpdateNews.Take(Updates.CurrentVersion, LoadRepo()) : null;
        Print(Welcome.Render(Term.Out, Updates.CurrentVersion, Random.Shared.Next(), room, news));
        return ExitCodes.Ok;
    }

    private static string LoadRepo()
    {
        try { return Profile.LoadConfig().Updates.Repo; }
        catch (System.Text.Json.JsonException) { return new UpdateOptions().Repo; }
    }

    private static void Print(List<Line> lines)
    {
        var caps = Term.Out;
        foreach (var line in lines) Console.WriteLine(Ansi.Render(line, caps).TrimEnd());
    }
}
