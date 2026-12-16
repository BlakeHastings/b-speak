using System.Text;
using BSpeak.Cli;

Console.OutputEncoding = new UTF8Encoding(false);
try
{
    return await Cli.RunAsync(args);
}
catch (UsageException u)
{
    Console.Error.WriteLine(u.Message);
    // Point at the page for the command they were typing, when there is one.
    var topic = args.FirstOrDefault(a => !a.StartsWith('-')) is { } first && BSpeak.Cli.Ui.Help.Find(first) is not null ? $" {first}" : "";
    Console.Error.WriteLine(topic.Length > 0 ? $"Run 'bspeak help{topic}' for its options and an example." : "Run 'bspeak help' for the list of commands.");
    return ExitCodes.Usage;
}
catch (HostUnavailableException h)
{
    Console.Out.WriteLine(Json.Error("host-unavailable", h.Message));
    return ExitCodes.HostUnavailable;
}
