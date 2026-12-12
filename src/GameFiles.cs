using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace KHHotfix
{
    // Compares the game's programs with the ones Steam installs for the build named in its manifest (appmanifest_2552430.acf).
    // A program older than Steam's means that the game folder holds files of an earlier version of the game (copied from
    // another PC or a backup, or swapped for mods), which can crash the game. Steam's "Verify integrity of game files"
    // puts the right ones back.
    internal static class GameFiles
    {
        public const string Manifest = "appmanifest_2552430.acf";

        internal static readonly string[] Programs =
        {
            "KINGDOM HEARTS FINAL MIX.exe", "KINGDOM HEARTS Re_Chain of Memories.exe", "KINGDOM HEARTS II FINAL MIX.exe",
            "KINGDOM HEARTS Birth by Sleep FINAL MIX.exe", "KINGDOM HEARTS Theater.exe", "KINGDOM HEARTS HD 1.5+2.5 Launcher.exe",
            "KINGDOM HEARTS HD 1.5+2.5 ReMIX.exe"
        };

        internal sealed class Build
        {
            public long Id;
            public uint[] Stamps;   // link time (PE TimeDateStamp) of each of Programs
        }

        // Steam builds whose programs are known, oldest first. A later build never ships older programs, so a newer Steam
        // build than the last one listed is checked against that one. 15194255 is the update of 2024-08-26 (programs
        // linked on 2024-07-22); the Steam release had KH1 66680B1E.
        internal static readonly Build[] Builds =
        {
            new Build { Id = 15194255, Stamps = new uint[] { 0x669E37CE, 0x669E38DF, 0x669E384A, 0x669E3897, 0x669E376D, 0x669E3909, 0x669E39AE } }
        };

        // The programs above come from depot 2552433 (64-bit Windows, every language but Japanese). Japanese installs
        // (depots 2552432, 2552434, 2552436) and Steam Deck installs (2552436, 2552437) get theirs from depots whose
        // programs are not known, so those installs are not judged.
        const string ProgramDepot = "2552433";
        static readonly string[] JapaneseDepots = { "2552432", "2552434", "2552436" };
        static readonly string[] DeckDepots = { "2552436", "2552437" };

        // Link times before 2024 (the Steam release) are not judged: no Steam build has them, and some compilers write a
        // hash there instead of a time.
        const uint SteamEra = 0x65920080;   // 2024-01-01

        internal sealed class OldExe
        {
            public string Name;
            public uint Stamp, Expected;
            public long Build;   // the Steam build Expected comes from
        }

        internal sealed class Result
        {
            public string BuildId;   // Steam build in the manifest, null without one
            public string Skipped;   // why the programs were not compared, null when they were
            public int Checked;      // programs compared
            public readonly Dictionary<string, uint> Stamps = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            public readonly List<OldExe> Old = new List<OldExe>();

            // For the session log and --game-files.
            public string Describe()
            {
                if (Skipped != null) return "not checked (" + Skipped + ")";
                return "Steam build " + BuildId + ", " + (Old.Count > 0 ? "OUTDATED: " + ReportText() : Checked + " program(s) checked, none older than Steam's");
            }

            // For the crash and bug reports.
            public string ReportText()
            {
                return string.Join("; ", Old.Select(o => o.Name + " " + o.Stamp.ToString("X8") + " is older than " + o.Expected.ToString("X8")
                    + " of Steam build " + o.Build.ToString(CultureInfo.InvariantCulture))) + ". Fix: verify the game files in Steam.";
            }

            // For the player, before the game starts.
            public string PlayerText()
            {
                bool one = Old.Count == 1;
                string names = one ? Old[0].Name : string.Join(", ", Old.Take(Old.Count - 1).Select(o => o.Name)) + " and " + Old[Old.Count - 1].Name;
                return "Your game is Steam build " + BuildId + ", but " + names + " in its folder " + (one ? "is" : "are")
                    + " from an older version of the game. Mixing old and new game files can make the game crash. Let Steam repair "
                    + (one ? "it" : "them") + ": in your Steam Library, right-click KINGDOM HEARTS -HD 1.5+2.5 ReMIX-, then "
                    + "Properties > Installed Files > Verify integrity of game files.";
            }
        }

        // Before launch: tells the player when programs are older than Steam's (every launch until they are repaired).
        public static void Check(string gameDir, Notices notices)
        {
            Result r = Inspect(gameDir);
            Log.Info("Game files: " + r.Describe());
            if (r.Old.Count > 0) notices.Add(r.PlayerText());
        }

        // Reads the link times of the programs in the game folder and compares them with the Steam build in the manifest
        // (steamapps\appmanifest_2552430.acf, two folders up).
        public static Result Inspect(string gameDir)
        {
            var r = new Result();
            foreach (string name in Programs)
            {
                uint? stamp = Stamp(Path.Combine(gameDir, name));
                if (stamp.HasValue) r.Stamps[name] = stamp.Value;
            }
            string acf = null;
            try
            {
                string path = Path.GetFullPath(Path.Combine(gameDir, @"..\..\" + Manifest));
                if (File.Exists(path)) acf = File.ReadAllText(path);
            }
            catch { }
            r.Skipped = acf == null ? "no Steam manifest " + Manifest : Compare(r, acf, Path.GetFileName(gameDir.TrimEnd('\\')));
            return r;
        }

        // Returns why the programs cannot be judged, or null after comparing them.
        static string Compare(Result r, string acf, string folder)
        {
            Match m = Regex.Match(acf, "\"buildid\"\\s+\"(\\d{1,18})\"");
            if (!m.Success) return "no Steam build in " + Manifest;
            r.BuildId = m.Groups[1].Value;
            Match dir = Regex.Match(acf, "\"installdir\"\\s+\"([^\"]*)\"");
            if (dir.Success && !dir.Groups[1].Value.Equals(folder, StringComparison.OrdinalIgnoreCase)) return Manifest + " is about another folder";
            var depots = new HashSet<string>();
            Match block = Regex.Match(acf, "\"InstalledDepots\"\\s*\\{((?:[^{}]|\\{[^{}]*\\})*)\\}");
            if (block.Success)
                foreach (Match d in Regex.Matches(block.Groups[1].Value, "\"(\\d+)\"\\s*\\{")) depots.Add(d.Groups[1].Value);
            if (JapaneseDepots.Any(id => depots.Contains(id)) || Regex.IsMatch(acf, "\"language\"\\s+\"japanese\"", RegexOptions.IgnoreCase)) return "Japanese version of the game";
            if (DeckDepots.Any(id => depots.Contains(id))) return "Steam Deck version of the game";
            if (!depots.Contains(ProgramDepot)) return "programs not from depot " + ProgramDepot;
            long build = long.Parse(r.BuildId, CultureInfo.InvariantCulture);
            Build known = Builds.LastOrDefault(b => b.Id <= build);
            if (known == null) return "Steam build " + r.BuildId + " is older than the builds this hotfix knows";
            for (int i = 0; i < Programs.Length; i++)
            {
                uint stamp;
                if (!r.Stamps.TryGetValue(Programs[i], out stamp)) continue;
                r.Checked++;
                if (stamp >= SteamEra && stamp < known.Stamps[i])
                    r.Old.Add(new OldExe { Name = Programs[i], Stamp = stamp, Expected = known.Stamps[i], Build = known.Id });
            }
            return null;
        }

        // Link time (PE TimeDateStamp) of a program; null when it is missing or not a program.
        internal static uint? Stamp(string exe)
        {
            try
            {
                if (!File.Exists(exe)) return null;
                var head = new byte[0x1000];
                int n;
                using (var fs = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) n = fs.Read(head, 0, head.Length);
                if (n < 0x40 || head[0] != 'M' || head[1] != 'Z') return null;
                int pe = BitConverter.ToInt32(head, 0x3C);
                if (pe < 0x40 || pe > n - 12 || BitConverter.ToUInt32(head, pe) != 0x4550) return null;
                return BitConverter.ToUInt32(head, pe + 8);
            }
            catch { return null; }
        }
    }
}
