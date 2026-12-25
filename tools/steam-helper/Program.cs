// Vortex Arena Steam helper (test version). MIT licence, see LICENSE.
//
// Loads Valve's Steam library, starts the game, and answers a few one-line questions from it over a named pipe, so
// that the game itself contains no Valve code. The library is not in this repository: pass its path.
//
//   vortex-steam-helper --lib PATH\steam_api64.dll [--app 480] --probe
//   vortex-steam-helper --lib PATH\steam_api64.dll [--app 480] -- GAME [ARGUMENTS...]
//
// The game finds the pipe's name in VORTEX_STEAM_PIPE. One line of text per message:
//   ticket        -> ticket HEX | error WHY      a sign-in ticket for a server to check with Valve
//   friends       -> friends ID,ID,...           the player's friends who are in this game now
//   status TEXT   -> ok | error WHY              what Steam shows friends about the match
//   overlay PAGE  -> ok                          open a Steam page: friends, players, settings
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

string? lib = null;
string app = "480";                              // Valve's public example program, until the game has a number of its own
bool probe = false;
var game = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--") { game.AddRange(args[(i + 1)..]); break; }
    if (args[i] == "--probe") probe = true;
    else if (args[i] == "--lib" && i + 1 < args.Length) lib = args[++i];
    else if (args[i] == "--app" && i + 1 < args.Length) app = args[++i];
    else { Console.Error.WriteLine($"unknown argument {args[i]}"); return 2; }
}
if (lib is null || (!probe && game.Count == 0)) { Console.Error.WriteLine("usage: --lib STEAM_LIBRARY [--app N] (--probe | -- GAME [ARGS])"); return 2; }

// Steam reads these when a program was not started from its own library; the game inherits them.
Environment.SetEnvironmentVariable("SteamAppId", app);
Environment.SetEnvironmentVariable("SteamGameId", app);

Steam? steam = null;
try { steam = Steam.Start(Path.GetFullPath(lib)); }
catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException) { Console.Error.WriteLine($"steam library: {e.Message}"); }
if (steam is null) Console.Error.WriteLine("Steam is not available; the game starts without it");

if (probe)
{
    if (steam is null) return 1;
    // Says that things work, never who the player or their friends are.
    Console.WriteLine($"signed in: {steam.LoggedOn}, application {steam.App}");
    (int all, List<ulong> here) = steam.Friends();
    Console.WriteLine($"friends: {all} in the list, {here.Count} in this program now");
    string answer = steam.Ticket();
    for (int i = 0; i < 40 && !answer.StartsWith("ticket "); i++)
    {
        steam.Pump();
        Thread.Sleep(50);
        answer = steam.Ticket();
    }
    Console.WriteLine(answer.StartsWith("ticket ") ? $"sign-in ticket: {(answer.Length - 7) / 2} bytes" : answer);
    steam.Dispose();
    return 0;
}

string pipe = "vortex-steam-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8));
var start = new ProcessStartInfo(game[0]) { UseShellExecute = false };
foreach (string a in game.Skip(1)) start.ArgumentList.Add(a);
if (steam is not null)
{
    start.Environment["VORTEX_STEAM_PIPE"] = pipe;
    // Steam sets this for the games it starts itself; without it its overlay does not attach to a Vulkan game.
    start.Environment["ENABLE_VK_LAYER_VALVE_steam_overlay_1"] = "1";
}
using Process child = Process.Start(start)!;

// Everything that touches Steam happens on this thread, between the callbacks.
using var end = new CancellationTokenSource();
Task serve = steam is null ? Task.CompletedTask : Serve(pipe, steam, end.Token);
while (!child.WaitForExit(50)) steam?.Pump();
end.Cancel();
try { serve.Wait(1000); } catch (AggregateException) { }
steam?.Dispose();
return child.ExitCode;

static async Task Serve(string name, Steam steam, CancellationToken end)
{
    while (!end.IsCancellationRequested)
    {
        // This user only, one game at a time.
        await using var stream = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await stream.WaitForConnectionAsync(end);
        using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 1024, leaveOpen: true);
        try
        {
            while (await reader.ReadLineAsync(end) is { } line)
                await stream.WriteAsync(Encoding.UTF8.GetBytes(await steam.Ask(line) + "\n"), end);
        }
        catch (IOException) { }                  // the game closed its end
    }
}

/// <summary>The few calls of Valve's library this uses, bound by name at run time.</summary>
internal sealed unsafe class Steam : IDisposable
{
    private readonly nint _lib, _user, _friends, _utils;
    private readonly int _pipe;
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Line, TaskCompletionSource<string> Reply)> _asked = new();
    private uint _ticket;

    private Steam(nint lib)
    {
        _lib = lib;
        ((delegate* unmanaged[Cdecl]<void>)F("SteamAPI_ManualDispatch_Init"))();
        _pipe = ((delegate* unmanaged[Cdecl]<int>)F("SteamAPI_GetHSteamPipe"))();
        (_user, _friends, _utils) = (Interface("SteamUser", 20, 26), Interface("SteamFriends", 17, 20), Interface("SteamUtils", 9, 12));
    }

    public static Steam? Start(string path)
    {
        nint lib = NativeLibrary.Load(path);
        // The name changed between versions of the library.
        if (NativeLibrary.TryGetExport(lib, "SteamAPI_InitFlat", out nint flat))
        {
            byte* why = stackalloc byte[1024];
            if (((delegate* unmanaged[Cdecl]<byte*, int>)flat)(why) == 0) return new Steam(lib);
            Console.Error.WriteLine("steam: " + Marshal.PtrToStringUTF8((nint)why));
            return null;
        }
        return ((delegate* unmanaged[Cdecl]<byte>)NativeLibrary.GetExport(lib, "SteamAPI_Init"))() != 0 ? new Steam(lib) : null;
    }

    private nint F(string name) => NativeLibrary.GetExport(_lib, name);

    private nint Interface(string name, int from, int to)
    {
        for (int v = to; v >= from; v--)
            if (NativeLibrary.TryGetExport(_lib, $"SteamAPI_{name}_v{v:000}", out nint f)) return ((delegate* unmanaged[Cdecl]<nint>)f)();
        throw new EntryPointNotFoundException($"SteamAPI_{name}_v{from:000} to v{to:000}");
    }

    public bool LoggedOn => ((delegate* unmanaged[Cdecl]<nint, byte>)F("SteamAPI_ISteamUser_BLoggedOn"))(_user) != 0;
    public uint App => ((delegate* unmanaged[Cdecl]<nint, uint>)F("SteamAPI_ISteamUtils_GetAppID"))(_utils);

    /// <summary>How many friends the player has, and which of them are in this program right now.</summary>
    public (int All, List<ulong> Here) Friends()
    {
        const int regular = 4;
        var here = new List<ulong>();
        int n = ((delegate* unmanaged[Cdecl]<nint, int, int>)F("SteamAPI_ISteamFriends_GetFriendCount"))(_friends, regular);
        var at = (delegate* unmanaged[Cdecl]<nint, int, int, ulong>)F("SteamAPI_ISteamFriends_GetFriendByIndex");
        var plays = (delegate* unmanaged[Cdecl]<nint, ulong, byte*, byte>)F("SteamAPI_ISteamFriends_GetFriendGamePlayed");
        byte* info = stackalloc byte[64];        // FriendGameInfo_t: the program's 64-bit number first, its low 24 bits the application
        uint app = App;
        for (int i = 0; i < n; i++)
        {
            ulong id = at(_friends, i, regular);
            if (plays(_friends, id, info) != 0 && (*(ulong*)info & 0xFFFFFF) == app) here.Add(id);
        }
        return (n, here);
    }

    /// <summary>A ticket a server can hand to Valve to learn, for certain, whose Steam account this is.</summary>
    public string Ticket()
    {
        if (_ticket != 0) ((delegate* unmanaged[Cdecl]<nint, uint, void>)F("SteamAPI_ISteamUser_CancelAuthTicket"))(_user, _ticket);
        byte* data = stackalloc byte[1024];
        uint length = 0;
        // Newer libraries take a fourth argument, whom the ticket is for; older ones ignore it.
        _ticket = ((delegate* unmanaged[Cdecl]<nint, byte*, int, uint*, void*, uint>)F("SteamAPI_ISteamUser_GetAuthSessionTicket"))(_user, data, 1024, &length, null);
        return _ticket == 0 || length == 0 ? $"error no ticket (handle {_ticket}, {length} bytes)" : "ticket " + Convert.ToHexString(new ReadOnlySpan<byte>(data, (int)length));
    }

    private string Status(string text)
    {
        fixed (byte* key = "status\0"u8) fixed (byte* value = Encoding.UTF8.GetBytes(text + "\0"))
            return ((delegate* unmanaged[Cdecl]<nint, byte*, byte*, byte>)F("SteamAPI_ISteamFriends_SetRichPresence"))(_friends, key, value) != 0 ? "ok" : "error refused";
    }

    private string Overlay(string page)
    {
        if (page is not ("friends" or "players" or "settings")) return "error unknown page";
        fixed (byte* p = Encoding.UTF8.GetBytes(page + "\0"))
            ((delegate* unmanaged[Cdecl]<nint, byte*, void>)F("SteamAPI_ISteamFriends_ActivateGameOverlay"))(_friends, p);
        return "ok";
    }

    public Task<string> Ask(string line)
    {
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _asked.Enqueue((line, reply));
        return reply.Task;
    }

    /// <summary>Let Steam do its work and answer what the game asked.</summary>
    public void Pump()
    {
        ((delegate* unmanaged[Cdecl]<int, void>)F("SteamAPI_ManualDispatch_RunFrame"))(_pipe);
        byte* message = stackalloc byte[32];
        while (((delegate* unmanaged[Cdecl]<int, byte*, byte>)F("SteamAPI_ManualDispatch_GetNextCallback"))(_pipe, message) != 0)
            ((delegate* unmanaged[Cdecl]<int, void>)F("SteamAPI_ManualDispatch_FreeLastCallback"))(_pipe);
        while (_asked.TryDequeue(out var q))
        {
            string[] w = q.Line.Split(' ', 2);
            string rest = w.Length > 1 ? w[1] : "";
            q.Reply.SetResult(w[0] switch
            {
                "ticket" => Ticket(),
                "friends" => "friends " + string.Join(',', Friends().Here),
                "status" => Status(rest.Length > 200 ? rest[..200] : rest),
                "overlay" => Overlay(rest),
                _ => "error unknown",
            });
        }
    }

    public void Dispose() => ((delegate* unmanaged[Cdecl]<void>)F("SteamAPI_Shutdown"))();
}
