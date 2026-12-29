using VortexArena.Common.Config;

namespace VortexArena.Server;

/// <summary>Running a command the players voted for.</summary>
public sealed partial class Commands
{
    /// <summary>
    /// The console interpreter whose aliases a voted command may name: the one that owns this world's cvars. The host
    /// sets it when the world shares the operator's console; otherwise the world's own config is used.
    /// </summary>
    public ConfigInterpreter? VoteInterpreter { get; set; }

    private ConfigInterpreter? VoteConsole => VoteInterpreter ?? _world.LoadedConfig;

    /// <summary>
    /// Run a command that passed its vote (QC VoteAccept's <c>localcmd</c>). In DarkPlaces that goes through the
    /// console; <see cref="Execute"/> on its own knows no aliases, no <c>exec</c> and no bare <c>cvar value</c>, so a
    /// passed <c>bots</c> used to end as "Unknown command". A command of the server's always goes first. The alias body is the operator's and may do what it likes; what the
    /// player added to it is checked again here, so that it can never become a command of its own.
    /// </summary>
    public CommandContext ExecuteVoted(string commandLine)
    {
        string[] argv = Tokenize(commandLine);
        if (argv.Length == 0 || VoteConsole is not { } interpreter || Has(argv[0]))
            return Execute(commandLine, isServerConsole: true);

        var ctx = new CommandContext(argv, true, null, commandLine);
        if (!VoteController.CheckNasty(commandLine))
        {
            ctx.Print("^1Syntax error in command.");
            return ctx;
        }

        var previous = interpreter.HostCommandHandler;
        var unknown = interpreter.UnknownCommandHandler;
        interpreter.HostCommandHandler = (name, line) => VotedServerCommand(ctx, name, line);
        // What nobody here knows is reported, not passed on to the console of whoever hosts the match.
        interpreter.UnknownCommandHandler = (name, _) => ctx.Print($"Unknown command \"{name}\"");
        try { interpreter.ExecuteLine(commandLine); }
        finally
        {
            interpreter.HostCommandHandler = previous;
            interpreter.UnknownCommandHandler = unknown;
        }
        return ctx;
    }

    private bool VotedServerCommand(CommandContext ctx, string name, string line)
    {
        // "sv_cmd x" and "cmd x" are what the shipped qc_cmd_* aliases turn into on a server and on a listen host.
        if (name.Equals("sv_cmd", StringComparison.OrdinalIgnoreCase) || name.Equals("cmd", StringComparison.OrdinalIgnoreCase))
            line = new CommandContext(Tokenize(line), true, null, line).RawTail(1);
        // The interpreter sets cvars itself, the way a line of a config file does.
        else if (!Has(name) || name.ToLowerInvariant() is "set" or "seta")
            return false;

        string output = Execute(line, isServerConsole: true).Output;
        if (output.Length > 0) ctx.Print(output.TrimEnd());
        return true;
    }
}
