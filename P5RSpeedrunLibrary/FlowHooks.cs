using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.X86;

namespace P5RSpeedrunLibrary;

/// <summary>A part's handler for a flow command: do something before and/or after <see cref="FlowCall.Next"/>, or
/// return without calling it to not run the command (1 = done, 0 = call me again next frame).</summary>
public delegate int FlowHandler(FlowCall call);

/// <summary>
/// One hook per flow command, shared by every part that wants that command.
///
/// Script commands are hooked by name (<see cref="FlowCommands.FindHandler"/>). Several parts hook the same command
/// (FADEIN, WAIT, MSG, CALL_FIELD, ...); each registers a <see cref="FlowHandler"/> here instead of its own hook.
/// Handlers run in the order they were registered, each calling <see cref="FlowCall.Next"/> to run the rest (the next
/// handler, finally the game's handler). A handler that throws is logged; if it hadn't run the rest yet, the rest runs,
/// so a failing part never stops a command (its <c>onError</c> can reset the part's state).
///
/// <see cref="FlowCaller"/> calls go through these hooks too (with the global context pointing at its own context).
///
/// Every cut goes through here: when a handler doesn't run the game's command (returns without
/// <see cref="FlowCall.Next"/>) or changes an argument (<see cref="FlowCall.SetArg"/>), <see cref="Cut"/> is called
/// with the part's name. Persona5CSR keeps the remembered fast-forward there (a cut scene often ends before the
/// fast-forward task has turned on, and the game then remembers fast-forward as off), so no part has to remember it.
/// Game thread only.
/// </summary>
public static class FlowHooks
{
    /// <summary>Called with the owning part's name whenever a handler cuts a command: skips it, or changes an
    /// argument. Null: nothing to do.</summary>
    public static Action<string>? Cut;

    [Function(CallingConventions.Fastcall)]
    internal delegate int FlowCommand();

    internal sealed record Entry(string Owner, FlowHandler Handler, Action? OnError);

    internal sealed class Command
    {
        public required string Name;
        public IHook<FlowCommand> Hook = null!;
        public readonly List<Entry> Entries = new();

        public int Run(int index, IntPtr context)
        {
            if (index >= Entries.Count)
                return Hook.OriginalFunction();
            var entry = Entries[index];
            var call = new FlowCall(this, index, context);
            try
            {
                var result = entry.Handler(call);
                if (!call.Ran)
                    Cut?.Invoke(entry.Owner); // the game's command didn't run: a cut
                return result;
            }
            catch (Exception e)
            {
                try
                {
                    entry.OnError?.Invoke();
                }
                catch
                {
                    // never throw into the game
                }
                Game.Log($"{entry.Owner}: {Name} failed: {e.Message}");
                return call.Ran ? call.Result : Run(index + 1, context);
            }
        }
    }

    private static readonly Dictionary<string, Command?> Commands = new();

    /// <summary>Registers <paramref name="handlers"/> for <paramref name="owner"/>, all or none: false (and nothing
    /// registered, logged) if a command isn't found.</summary>
    public static bool On(string owner, Action? onError, params (string Command, FlowHandler Handler)[] handlers)
    {
        var missing = handlers.Select(h => h.Command).Where(name => Get(name) == null).ToArray();
        if (missing.Length > 0)
        {
            Game.Log($"{owner}: {string.Join(", ", missing)} not found (unsupported game version?); off.");
            return false;
        }

        foreach (var (name, handler) in handlers)
            Get(name)!.Entries.Add(new Entry(owner, handler, onError));
        return true;
    }

    public static bool On(string owner, params (string Command, FlowHandler Handler)[] handlers) =>
        On(owner, null, handlers);

    /// <summary>The command's shared hook, created on first use; null if the command isn't found.</summary>
    private static Command? Get(string name)
    {
        if (Commands.TryGetValue(name, out var command))
            return command;

        var handler = FlowCommands.FindHandler(name);
        if (handler == IntPtr.Zero)
        {
            Commands[name] = null;
            return null;
        }

        command = new Command { Name = name };
        var self = command;
        command.Hook = Game.Hooks.CreateHook<FlowCommand>(() => self.Run(0, Script.Current), handler).Activate();
        Commands[name] = command;
        Game.Log($"Hooked {name} at 0x{handler:X}.");
        return command;
    }
}

/// <summary>One call of a flow command, as one handler in <see cref="FlowHooks"/> sees it.</summary>
public sealed unsafe class FlowCall
{
    private readonly FlowHooks.Command _command;
    private readonly int _index;

    internal FlowCall(FlowHooks.Command command, int index, IntPtr context)
    {
        _command = command;
        _index = index;
        Context = context;
    }

    /// <summary>The running script's context (zero if none).</summary>
    public IntPtr Context { get; }

    public string Command => _command.Name;

    internal bool Ran { get; private set; }
    internal int Result { get; private set; }

    /// <summary>Runs the rest of the command (later handlers, then the game's handler) and returns its result.</summary>
    public int Next()
    {
        Result = _command.Run(_index + 1, Context);
        Ran = true;
        return Result;
    }

    /// <summary>True on the command's first call (the script's wait state is 0).</summary>
    public bool FirstCall => Script.IsFirstCall(Context);

    /// <summary>Argument slot <paramref name="index"/> in the context, or null.</summary>
    public long* Arg(int index) => Script.Arg(Context, index);

    public bool ArgIs(int index, long value) => Script.ArgIs(Context, index, value);

    /// <summary>Int argument <paramref name="index"/>, read by the game's own reader (-1 if unavailable).</summary>
    public int IntArg(byte index) => Script.IntArg(index);

    /// <summary>Sets argument <paramref name="index"/> to <paramref name="to"/> if it is <paramref name="from"/>,
    /// before the game's handler reads it. True if it did.</summary>
    public bool SetArg(int index, long from, long to)
    {
        var arg = Arg(index);
        if (arg == null || *arg != from)
            return false;
        *arg = to;
        FlowHooks.Cut?.Invoke(_command.Entries[_index].Owner); // a shortened wait, fade or camera move: a cut
        return true;
    }

    /// <summary>Where commands like GET_COUNT leave their result.</summary>
    public long ReturnValue => *(long*)(Context + Script.ReturnValueOffset);
}
