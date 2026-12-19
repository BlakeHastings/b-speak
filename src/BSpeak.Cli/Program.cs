using System.Text;
using BSpeak.Cli;
using BSpeak.Cli.Ui;

Console.OutputEncoding = new UTF8Encoding(false);
try
{
    return await Cli.RunAsync(args);
}
catch (UsageException u)
{
    // Point at the page for the command they were typing, when there is one.
    var first = args.FirstOrDefault(a => !a.StartsWith('-'));
    var topic = first is not null && Help.Find(first) is not null ? first : null;
    if (Screens.ForPerson(Args.Parse(args)))
    {
        foreach (var line in Screens.UsageError(Term.Err, u.Message, topic)) Console.Error.WriteLine(Ansi.Render(line, Term.Err).TrimEnd());
        return ExitCodes.Usage;
    }
    Console.Error.WriteLine(u.Message);
    Console.Error.WriteLine(topic is not null ? $"Run 'bspeak help {topic}' for its options and an example." : "Run 'bspeak help' for the list of commands.");
    return ExitCodes.Usage;
}
catch (HostUnavailableException h)
{
    if (Screens.ForPerson(Args.Parse(args))) Screens.Print(Layout.Failed(Term.Out, h.Message));
    else Console.Out.WriteLine(Json.Error("host-unavailable", h.Message));
    return ExitCodes.HostUnavailable;
}
