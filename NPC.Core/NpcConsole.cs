using System;
using System.Collections.Generic;

namespace NPC.Core
{
    /// <summary>
    /// Console commands for every NPC mod, installed into the game's console by one patch. A name is
    /// never overwritten: one the game or another mod already has is refused and logged. Prefix yours
    /// with your mod's word (`buddy_follow`). docs/invariants.md#one-owner-per-console-command
    /// </summary>
    public static class NpcConsole
    {
        private sealed class Command(string owner, Action<string[]> run, string? usage, IEnumerable<string>? firstArguments)
        {
            public readonly string Owner = owner;
            public readonly Action<string[]> Run = run;
            public readonly string? Usage = usage;
            public readonly IEnumerable<string>? FirstArguments = firstArguments;
        }

        private static readonly Dictionary<string, Command> Commands = new(StringComparer.Ordinal);
        private static readonly List<string> Order = [];
        private static ConsoleMenu? _console;
        private static Dictionary<string, Action<string[]>>? _table;

        /// <summary>
        /// Adds `name` for `owner` (a mod name, for the log). Registered before the console exists, it is
        /// installed when it opens; after, at once. False when the name is taken.
        /// </summary>
        public static bool Register(string owner, string name, Action<string[]> run) =>
            Register(owner, name, run, null, null);

        /// <summary>
        /// Registers a command with optional usage text and native completion candidates for its first argument.
        /// </summary>
        public static bool Register(string owner, string name, Action<string[]> run, string? usage,
            IEnumerable<string>? firstArguments)
        {
            if (Commands.TryGetValue(name, out Command? existing))
            {
                NpcLog.Core.LogWarning($"[mod] Console command '{name}' already belongs to {existing.Owner} - {owner}'s is not registered");
                return false;
            }
            Command command = new(owner, run, usage, firstArguments);
            Commands[name] = command;
            Order.Add(name);
            if (_table != null) Install(name, command, _table);

            return true;
        }

        /// <summary>
        /// Registers `alias` for `owner` running the same as `target`, which must be registered already.
        /// A mod keeps its players' old command names this way.
        /// </summary>
        public static bool Alias(string owner, string alias, string target)
        {
            if (Commands.TryGetValue(target, out Command? command))
                return Register(owner, alias, command.Run, command.Usage, command.FirstArguments);

            NpcLog.Core.LogWarning($"[mod] Console alias '{alias}' of {owner}: no command '{target}' to run");
            return false;
        }

        /// <summary>
        /// Whether the game's console is open: overlays step aside and hotkeys stay quiet while it is.
        /// </summary>
        public static bool IsOpen
        {
            get
            {
                try
                {
                    GameManager gm = GameManager.Instance;
                    PlayerOverlay? overlay = gm != null && gm.GameCanvas != null ? gm.GameCanvas.PlayerOverlay : null;
                    return overlay != null && overlay.ConsoleMenu != null && overlay.ConsoleMenu.Opened;
                }
                catch
                {
                    return false; // safe fallback
                }
            }
        }

        /// <summary>
        /// Prints to the game console that last opened. Silent when there is none.
        /// </summary>
        public static void Print(string text)
        {
            if (_console == null) return;

            try
            {
                _console.Print(text);
            }
            catch (Exception ex)
            {
                // Console might be closed mid-print; keep the output visible in
                // the BepInEx log so command feedback is never lost entirely.
                NpcLog.Core.LogDebug("[mod] Console print failed: " + ex.Message);
            }
        }

        /// <summary>
        /// A switch argument: "on"/"off"/"true"/"false" at args[index], or `current` flipped when it is absent
        /// or unreadable.
        /// </summary>
        public static bool Toggle(string[] args, int index, bool current)
        {
            if (args.Length <= index) return !current;

            string value = args[index];
            if (bool.TryParse(value, out bool parsed)) return parsed;

            if (value.Equals("on", StringComparison.OrdinalIgnoreCase)) return true;

            if (value.Equals("off", StringComparison.OrdinalIgnoreCase)) return false;

            return !current;
        }

        /// <summary>
        /// From the ConsoleMenu.Init postfix: every command registered so far goes into this console.
        /// </summary>
        internal static void Attach(ConsoleMenu console)
        {
            if (console == null) return;

            Dictionary<string, Action<string[]>>? table = console.commands;
            if (table == null) return;

            _console = console;
            _table = table;
            Dictionary<string, List<string>> byOwner = [];
            foreach (string name in Order)
            {
                Command command = Commands[name];
                if (!Install(name, command, table)) continue;

                if (!byOwner.TryGetValue(command.Owner, out List<string>? names)) byOwner[command.Owner] = names = [];
                names.Add(name);
            }
            foreach (KeyValuePair<string, List<string>> entry in byOwner)
            {
                entry.Value.Sort(StringComparer.OrdinalIgnoreCase);
                Print(entry.Key + " commands registered (" + entry.Value.Count + "): " + string.Join(", ", entry.Value));
            }
        }

        private static bool Install(string name, Command command, Dictionary<string, Action<string[]>> table)
        {
            if (table.TryGetValue(name, out Action<string[]> present) && present != command.Run)
            {
                NpcLog.Core.LogWarning($"[mod] Console command '{name}' of {command.Owner} is taken by the game or a mod outside NPC.Core - not installed");
                return false;
            }
            table[name] = command.Run;
            if (_console != null)
            {
                if (!string.IsNullOrEmpty(command.Usage) && _console.usages is { } usages)
                    usages[name] = command.Usage;

                if (command.FirstArguments is { } firstArguments && _console.argumentValues is { } arguments)
                    arguments[name] = () => firstArguments;
            }
            return true;
        }
    }
}
