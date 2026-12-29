using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace com.clusterrr.hakchi_gui
{
    /// <summary>
    /// Reads games, selection, folders and settings back from the console. Nothing is ever written to the console here.
    /// </summary>
    class ReadBack
    {
        public const string ConfigPath = "/etc/preinit.d/p0000_config";
        const string RootFs = "/var/lib/hakchi/rootfs";
        const int MaxMenuDepth = 64;

        public class Entry
        {
            public string Code;
            public string Path; // directory of the local copy
            public string Name;
            public bool IsFolder;
            public int Target;  // folder entries: number of the menu they open
            public NesMenuFolder.Priority Position;
        }

        public class Setting
        {
            public string Name, Old, New;
            public Action Apply;
        }

        /// <summary>Everything this run keeps: copy of the console, backup of replaced PC files.</summary>
        public readonly string WorkDir;
        public string ConsoleDir { get { return Path.Combine(WorkDir, "console"); } }
        public string PcDir { get { return Path.Combine(WorkDir, "pc"); } }

        public readonly SortedDictionary<int, List<Entry>> Menus = new SortedDictionary<int, List<Entry>>();
        public readonly Dictionary<string, string> Config = new Dictionary<string, string>();
        public readonly List<Entry> Games = new List<Entry>();              // own games
        public readonly List<string> Originals = new List<string>();        // built-in games present in the menu
        public readonly List<Entry> NewGames = new List<Entry>();           // not on the PC
        public readonly List<Entry> DifferentGames = new List<Entry>();     // on the PC with other content
        public readonly List<Setting> Settings = new List<Setting>();
        public readonly List<string> Skipped = new List<string>();

        /// <summary>Folder mode that gives the menu found on the console. Custom: none of the automatic modes does.</summary>
        public NesMenuCollection.SplitStyle FoldersMode;
        public byte MaxGamesPerFolder;

        readonly NesDefaultGame[] originalGames;
        readonly string[] knownOriginals;

        public ReadBack(IEnumerable<NesDefaultGame> originalGames)
        {
            this.originalGames = originalGames.ToArray();
            knownOriginals = this.originalGames.Select(g => g.Code).ToArray();
            WorkDir = Path.Combine(Path.Combine(Program.BaseDirectoryExternal, "readback"), DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
        }

        static bool IsSnes
        {
            get { return ConfigIni.ConsoleType == MainForm.ConsoleType.SNES || ConfigIni.ConsoleType == MainForm.ConsoleType.SuperFamicom; }
        }

        #region Console access
        static int Run(string command, Stream output, int timeout)
        {
#if READBACK_TEST
            var fake = Environment.GetEnvironmentVariable("HAKCHI_FAKE_CONSOLE");
            var file = command.StartsWith("tar") ? "games.tar" : command.Contains("boardtype") ? "board.txt" : command.StartsWith("du") ? "du.txt" : "config.txt";
            var data = File.ReadAllBytes(Path.Combine(fake, file));
            output.Write(data, 0, data.Length);
            return 0;
#else
            return MainForm.Clovershell.Execute(command, null, output, null, timeout, true);
#endif
        }

        static string RunText(string command)
        {
            using (var stream = new MemoryStream())
            {
                Run(command, stream, 5000);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }

        /// <summary>Reports bytes written, so that the copy can show its progress.</summary>
        class ProgressFile : FileStream
        {
            readonly Action<long> report;
            long total, shown;
            public ProgressFile(string path, Action<long> report) : base(path, FileMode.Create, FileAccess.ReadWrite) { this.report = report; }
            public override void Write(byte[] array, int offset, int count)
            {
                base.Write(array, offset, count);
                total += count;
                if (total - shown < 1024 * 1024) return;
                shown = total;
                report(total);
            }
        }

        /// <summary>Copies the state of the console to WorkDir. progress(done, total) in bytes.</summary>
        public void Fetch(Action<long, long> progress)
        {
            var board = RunText("cat /etc/clover/boardtype").Trim();
            if (board.Length > 0 && (board == "dp-shvc") != IsSnes)
                throw new Exception(ReadBackText.T("The connected console does not match the console type selected in the settings menu.",
                    "Die angeschlossene Konsole passt nicht zum Konsolentyp, der im Menü Einstellungen gewählt ist."));

            ParseConfig(RunText("cat " + ConfigPath + " || true"));

            var gamesPath = RootFs + NesMiniApplication.GamesCloverPath;
            long total = 0;
            var du = Regex.Match(RunText("du -sk " + gamesPath + " || true"), @"^\s*(\d+)");
            if (du.Success) total = long.Parse(du.Groups[1].Value) * 1024;

            Directory.CreateDirectory(ConsoleDir);
            var tarPath = Path.Combine(WorkDir, "games.tar");
            using (var tar = new ProgressFile(tarPath, delegate (long done) { progress(done, total); }))
            {
                Run("tar -cf - -C " + gamesPath + " .", tar, 30000);
                tar.Seek(0, SeekOrigin.Begin);
                ExtractTar(tar, Path.Combine(ConsoleDir, "games"), Skipped);
            }
            File.Delete(tarPath);
            ParseMenus(Path.Combine(ConsoleDir, "games"));
        }

        void ParseConfig(string text)
        {
            Directory.CreateDirectory(ConsoleDir);
            File.WriteAllText(Path.Combine(ConsoleDir, "p0000_config"), text);
            foreach (var line in text.Split('\n'))
            {
                var m = Regex.Match(line.TrimEnd('\r', ' '), @"^\s*cfg_(\w+)=(.*)$");
                if (!m.Success) continue;
                var value = m.Groups[2].Value;
                if (value.Length >= 2 && (value[0] == '\'' || value[0] == '"') && value[value.Length - 1] == value[0])
                    value = value.Substring(1, value.Length - 2);
                Config[m.Groups[1].Value] = value.Replace(@"\'", "'"); // hakchi appends, so the last line counts
            }
        }
        #endregion

        #region Tar
        /// <summary>Extracts files and directories. Links (the built-in games) only leave their directory.</summary>
        internal static void ExtractTar(Stream tar, string target, List<string> skipped)
        {
            var header = new byte[512];
            string longName = null;
            var root = Path.GetFullPath(target);
            Directory.CreateDirectory(root);
            while (true)
            {
                if (!ReadFull(tar, header, 512))
                    throw new Exception(ReadBackText.T("The copy from the console is incomplete. Please try again.",
                        "Die Kopie von der Konsole ist unvollständig. Bitte noch einmal versuchen."));
                if (header.All(b => b == 0)) return;
                CheckHeader(header);
                var name = Field(header, 0, 100);
                if (Field(header, 257, 5) == "ustar" && header[262] == 0 && header[345] != 0)
                    name = Field(header, 345, 155) + "/" + name;
                long size = Convert.ToInt64("0" + Field(header, 124, 12).Trim(), 8);
                var type = (char)header[156];
                if (type == 'L')
                {
                    var buffer = new byte[size];
                    if (!ReadFull(tar, buffer, buffer.Length)) throw new EndOfStreamException();
                    longName = Encoding.UTF8.GetString(buffer).TrimEnd('\0');
                    tar.Seek((512 - size % 512) % 512, SeekOrigin.Current);
                    continue;
                }
                if (longName != null) name = longName;
                longName = null;
                var path = SafePath(root, name);
                if (path == null)
                    skipped.Add(name);
                else if (type == '5')
                    Directory.CreateDirectory(path);
                else if (type == '0' || type == '\0')
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    using (var file = File.Create(path))
                    {
                        var buffer = new byte[65536];
                        for (long left = size; left > 0;)
                        {
                            int part = (int)Math.Min(left, buffer.Length);
                            if (!ReadFull(tar, buffer, part))
                                throw new Exception(ReadBackText.T("The copy from the console is incomplete. Please try again.",
                                    "Die Kopie von der Konsole ist unvollständig. Bitte noch einmal versuchen."));
                            file.Write(buffer, 0, part);
                            left -= part;
                        }
                    }
                    tar.Seek((512 - size % 512) % 512, SeekOrigin.Current);
                    continue;
                }
                else if (type == '1') // second name of a file that is already extracted
                {
                    var source = SafePath(root, Field(header, 157, 100));
                    if (source != null && File.Exists(source)) File.Copy(source, path, true);
                    else skipped.Add(name);
                }
                if (type != '1' && type != '2' && type != '5')
                    tar.Seek((size + 511) / 512 * 512, SeekOrigin.Current);
            }
        }

        static void CheckHeader(byte[] header)
        {
            int sum = 0;
            for (int i = 0; i < 512; i++)
                sum += i >= 148 && i < 156 ? 32 : header[i];
            int stored = -1;
            try { stored = Convert.ToInt32(Field(header, 148, 8).Trim(), 8); } catch { }
            if (sum != stored)
                throw new Exception(ReadBackText.T("The copy from the console is damaged. Please try again.",
                    "Die Kopie von der Konsole ist beschädigt. Bitte noch einmal versuchen."));
        }

        static bool ReadFull(Stream stream, byte[] buffer, int count)
        {
            int pos = 0;
            while (pos < count)
            {
                int l = stream.Read(buffer, pos, count - pos);
                if (l <= 0) return false;
                pos += l;
            }
            return true;
        }

        static string Field(byte[] header, int pos, int len)
        {
            int l = 0;
            while (l < len && header[pos + l] != 0) l++;
            return Encoding.UTF8.GetString(header, pos, l);
        }

        static string SafePath(string root, string name)
        {
            var parts = name.Split('/').Where(p => p.Length > 0 && p != ".").ToArray();
            foreach (var p in parts)
                if (p == ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
            return parts.Length == 0 ? root : Path.Combine(root, string.Join(Path.DirectorySeparatorChar.ToString(), parts));
        }
        #endregion

        #region Menus
        void ParseMenus(string gamesDir)
        {
            ParseMenu(0, gamesDir);
            foreach (var dir in Directory.GetDirectories(gamesDir))
                if (Regex.IsMatch(Path.GetFileName(dir), @"^\d{3}$"))
                    ParseMenu(int.Parse(Path.GetFileName(dir)), dir);
            if (Games.Count == 0 && Originals.Count == 0)
                throw new Exception(ReadBackText.T("There is no game list written by hakchi on this console.",
                    "Auf dieser Konsole ist keine von hakchi geschriebene Spieleliste."));
        }

        void ParseMenu(int index, string dir)
        {
            var menu = Menus[index] = new List<Entry>();
            foreach (var gameDir in Directory.GetDirectories(dir, "CLV-*").OrderBy(d => d, StringComparer.Ordinal))
            {
                var code = Path.GetFileName(gameDir);
                var desktop = Path.Combine(gameDir, code + ".desktop");
                if (!File.Exists(desktop)) { Skipped.Add(code); continue; }
                var entry = new Entry() { Code = code, Path = gameDir, Name = code };
                string exec = "", date = "";
                foreach (var line in File.ReadAllLines(desktop))
                {
                    if (line.StartsWith("Name=")) entry.Name = line.Substring(5).Trim();
                    else if (line.StartsWith("Exec=")) exec = line.Substring(5).Trim();
                    else if (line.StartsWith("ReleaseDate=")) date = line.Substring(12).Trim();
                }
                var chmenu = Regex.Match(exec, @"^/bin/chmenu\s+(\d+)");
                if (chmenu.Success)
                {
                    entry.IsFolder = true;
                    entry.Target = int.Parse(chmenu.Groups[1].Value);
                    entry.Position = PositionFromDate(date);
                }
                else if (knownOriginals.Contains(code))
                {
                    if (!Originals.Contains(code)) Originals.Add(code);
                }
                else if (!Games.Any(g => g.Code == code))
                    Games.Add(entry);
                menu.Add(entry);
            }
        }

        static NesMenuFolder.Priority PositionFromDate(string date)
        {
            // hakchi sorts the menu with these made-up dates, see NesMenuFolder.Position
            switch (date)
            {
                case "0000-00-00": return NesMenuFolder.Priority.Leftmost;
                case "1111-11-11": return NesMenuFolder.Priority.Left;
                case "8888-88-88": return NesMenuFolder.Priority.Rightmost;
                case "9999-99-99": return NesMenuFolder.Priority.Back;
                default: return NesMenuFolder.Priority.Right;
            }
        }

        public int FolderCount { get { return Menus.Count - 1; } }

        /// <summary>The menu tree in the format of FoldersManagerForm.</summary>
        public string FoldersXml()
        {
            var xml = new XmlDocument();
            var tree = xml.CreateElement("Tree");
            xml.AppendChild(tree);
            AddMenu(xml, tree, 0, new List<int>(), LoadIcons(), 0);
            using (var stringWriter = new StringWriter())
            using (var writer = new XmlTextWriter(stringWriter))
            {
                writer.Formatting = Formatting.Indented;
                writer.WriteStartDocument();
                xml.WriteTo(writer);
                writer.WriteEndDocument();
                writer.Flush();
                return stringWriter.ToString();
            }
        }

        void AddMenu(XmlDocument xml, XmlElement parent, int index, List<int> used, Dictionary<string, Color[]> icons, int depth)
        {
            used.Add(index);
            var menu = Menus[index];
            // Menus that are linked from here belong here, so claim them before going deeper (pages link to each other)
            var folders = menu.Where(e => e.IsFolder && Menus.ContainsKey(e.Target) && !used.Contains(e.Target)
                && e.Position != NesMenuFolder.Priority.Back).ToList();
            foreach (var f in folders) used.Add(f.Target);
            foreach (var e in menu)
            {
                if (e.IsFolder)
                {
                    if (!folders.Contains(e) || depth > MaxMenuDepth) continue;
                    var node = xml.CreateElement("Folder");
                    node.SetAttribute("name", e.Name);
                    node.SetAttribute("icon", FindIcon(e, icons));
                    node.SetAttribute("position", ((byte)e.Position).ToString());
                    parent.AppendChild(node);
                    AddMenu(xml, node, e.Target, used, icons, depth + 1);
                }
                else
                {
                    var node = xml.CreateElement(Originals.Contains(e.Code) ? "OriginalGame" : "Game");
                    node.SetAttribute("code", e.Code);
                    node.SetAttribute("name", e.Name);
                    parent.AppendChild(node);
                }
            }
        }

        // The console only has the finished picture of a folder icon, so look for the icon that gives the same picture
        static Dictionary<string, Color[]> LoadIcons()
        {
            var icons = new Dictionary<string, Color[]>();
            var dir = NesMenuFolder.FolderImagesDirectory;
            if (!Directory.Exists(dir)) return icons;
            foreach (var file in Directory.GetFiles(dir, "*.png"))
            {
                var id = Path.GetFileNameWithoutExtension(file);
                try { icons[id] = Pixels(new NesMenuFolder(id, id).ImageThumbnail); } catch { }
            }
            return icons;
        }

        static Color[] Pixels(Image image)
        {
            using (var bitmap = new Bitmap(image))
            {
                var result = new Color[1 + bitmap.Width * bitmap.Height];
                result[0] = Color.FromArgb(bitmap.Width, bitmap.Height, 0);
                for (int i = 1; i < result.Length; i++)
                    result[i] = bitmap.GetPixel((i - 1) % bitmap.Width, (i - 1) / bitmap.Width);
                return result;
            }
        }

        static string FindIcon(Entry folder, Dictionary<string, Color[]> icons)
        {
            var best = "folder";
            try
            {
                var file = Path.Combine(folder.Path, folder.Code + "_small.png");
                if (!File.Exists(file)) return best;
                Color[] picture;
                using (var image = NesMiniApplication.LoadBitmap(file)) picture = Pixels(image);
                double bestDiff = 6; // mean difference per pixel, only allows for rounding
                foreach (var id in icons.Keys.OrderBy(k => k == "folder" ? "" : k))
                {
                    var icon = icons[id];
                    if (icon.Length != picture.Length || icon[0] != picture[0]) continue;
                    double diff = 0;
                    for (int i = 1; i < icon.Length; i++)
                    {
                        Color a = icon[i], b = picture[i];
                        if (a.A < 8 && b.A < 8) continue;
                        diff += Math.Abs(a.A - b.A) + Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
                    }
                    diff /= icon.Length;
                    if (diff < bestDiff) { bestDiff = diff; best = id; }
                }
            }
            catch { }
            return best;
        }
        #endregion

        #region Comparison with the PC
        public void Compare()
        {
            foreach (var game in Games)
            {
                var pc = Path.Combine(NesMiniApplication.GamesDirectory, game.Code);
                if (!File.Exists(Path.Combine(pc, game.Code + ".desktop"))) NewGames.Add(game);
                else if (!SameFiles(pc, game.Path)) DifferentGames.Add(game);
            }
            CompareSettings();
            DetectFoldersMode();
        }

        // The console does not store the folder mode, so build the menu with every mode and look for the one that gives the same menu
        void DetectFoldersMode()
        {
            FoldersMode = NesMenuCollection.SplitStyle.Custom;
            MaxGamesPerFolder = ConfigIni.MaxGamesPerFolder;
            if (ConfigIni.FoldersMode == NesMenuCollection.SplitStyle.Custom && FolderCount > 0) return;

            var elements = Games.Select(g => (INesMenuElement)NesMiniApplication.FromDirectory(g.Path)).OrderBy(g => g.Name)
                .Concat(originalGames.Where(g => Originals.Contains(g.Code)).Select(g => (INesMenuElement)g)).ToArray();
            var wanted = MenuSignature(Menus.Keys.Select(k => Menus[k].Where(e => !e.IsFolder).Select(e => e.Code)
                .Concat(new string[] { "folders:" + Menus[k].Count(e => e.IsFolder) })));

            // The mode chosen on the PC goes first if it fits, then "no folders", then the others in the order of the menu
            var modes = new List<NesMenuCollection.SplitStyle>();
            if (ConfigIni.FoldersMode != NesMenuCollection.SplitStyle.Custom) modes.Add(ConfigIni.FoldersMode);
            modes.Add(NesMenuCollection.SplitStyle.NoSplit);
            for (byte m = 2; m <= 9; m++) modes.Add((NesMenuCollection.SplitStyle)m);
            var sizes = new List<byte>() { ConfigIni.MaxGamesPerFolder };
            for (byte s = 20; s <= 100; s += s < 50 ? (byte)5 : (byte)10) sizes.Add(s); // the sizes offered in the menu
            foreach (var size in sizes)
                foreach (var mode in modes)
                {
                    var menu = new NesMenuCollection();
                    menu.AddRange(elements);
                    try { menu.Split(mode, size); } catch { continue; }
                    if (MenuSignature(menu) != wanted) continue;
                    FoldersMode = mode;
                    MaxGamesPerFolder = size;
                    return;
                }
        }

        static string MenuSignature(NesMenuCollection root)
        {
            var menus = new List<NesMenuCollection>() { root };
            for (int i = 0; i < menus.Count; i++)
                foreach (var e in menus[i])
                    if (e is NesMenuFolder && !menus.Contains((e as NesMenuFolder).ChildMenuCollection))
                        menus.Add((e as NesMenuFolder).ChildMenuCollection);
            return MenuSignature(menus.Select(m => m.Where(e => !(e is NesMenuFolder)).Select(e => e.Code)
                .Concat(new string[] { "folders:" + m.Count(e => e is NesMenuFolder) })));
        }

        // Main menu first, the numbers of the other menus do not matter
        static string MenuSignature(IEnumerable<IEnumerable<string>> menus)
        {
            var lines = menus.Select(m => string.Join(" ", m.OrderBy(c => c, StringComparer.Ordinal).ToArray())).ToArray();
            return string.Join("\n", lines.Take(1).Concat(lines.Skip(1).OrderBy(l => l, StringComparer.Ordinal)).ToArray());
        }

        public bool FoldersDiffer
        {
            get
            {
                return FoldersMode == NesMenuCollection.SplitStyle.Custom || FoldersMode != ConfigIni.FoldersMode || MaxGamesPerFolder != ConfigIni.MaxGamesPerFolder;
            }
        }

        static bool SameFiles(string pc, string console)
        {
            var a = RelativeFiles(pc);
            a.Remove(NesMiniApplication.GameGenieFileName); // never goes to the console
            var b = RelativeFiles(console);
            if (a.Count != b.Count) return false;
            var gameGenie = File.Exists(Path.Combine(pc, NesMiniApplication.GameGenieFileName));
            foreach (var name in a)
            {
                if (!b.Contains(name)) return false;
                if (gameGenie && !name.EndsWith(".desktop")) continue; // codes are applied to the copy on the console
                if (!SameContent(Path.Combine(pc, name), Path.Combine(console, name))) return false;
            }
            return true;
        }

        static List<string> RelativeFiles(string dir)
        {
            return Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Select(f => f.Substring(dir.Length + 1).ToLower()).ToList();
        }

        static bool SameContent(string a, string b)
        {
            if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
            byte[] x = File.ReadAllBytes(a), y = File.ReadAllBytes(b);
            for (int i = 0; i < x.Length; i++)
                if (x[i] != y[i]) return false;
            return true;
        }

        void AddSetting(string name, string old, string value, Action apply)
        {
            if (old != value) Settings.Add(new Setting() { Name = name, Old = old, New = value, Apply = apply });
        }

        void CompareSettings()
        {
            string v;
            string on = ReadBackText.T("on", "an"), off = ReadBackText.T("off", "aus");
            if (Config.TryGetValue("clovercon_home_combination", out v))
            {
                uint combination;
                try { combination = Convert.ToUInt32(v, v.StartsWith("0x") || v.StartsWith("0X") ? 16 : 10); } catch { combination = 0; }
                if (combination == 0x7FFF)
                    AddSetting(ReadBackText.T("Menu by button combination", "Menü per Tastenkombination"), ConfigIni.ResetHack ? on : off, off,
                        delegate { ConfigIni.ResetHack = false; });
                else if (combination != 0)
                    AddSetting(ReadBackText.T("Menu by button combination", "Menü per Tastenkombination"),
                        ConfigIni.ResetHack ? Combination(ConfigIni.ResetCombination) : off, Combination(combination),
                        delegate { ConfigIni.ResetHack = true; ConfigIni.ResetCombination = combination; });
            }
            if (Config.TryGetValue("clovercon_autofire", out v))
            {
                var value = v == "1";
                AddSetting(ReadBackText.T("Autofire", "Dauerfeuer"), ConfigIni.AutofireHack ? on : off, value ? on : off, delegate { ConfigIni.AutofireHack = value; });
            }
            if (Config.TryGetValue("fontfix_enabled", out v))
            {
                var value = v == "y";
                AddSetting(ReadBackText.T("Extended font", "Erweiterter Zeichensatz"), ConfigIni.UseFont ? on : off, value ? on : off, delegate { ConfigIni.UseFont = value; });
            }
            if (Config.TryGetValue(IsSnes ? "snes_extra_args" : "nes_extra_args", out v))
            {
                var value = v;
                AddSetting(ReadBackText.T("Extra command line arguments", "Zusätzliche Befehlszeile"), ConfigIni.ExtraCommandLineArguments, value,
                    delegate { ConfigIni.ExtraCommandLineArguments = value; });
            }
            if (IsSnes) return; // the rest is always written as "off" for the SNES Mini
            if (Config.TryGetValue("disable_armet", out v))
            {
                var value = v == "y";
                AddSetting(ReadBackText.T("Epilepsy protection", "Epilepsieschutz"), ConfigIni.AntiArmetLevel > 0 ? on : off, value ? on : off,
                    delegate { ConfigIni.AntiArmetLevel = value ? (byte)2 : (byte)0; });
            }
            if (Config.TryGetValue("clovercon_autofire_xy", out v))
            {
                var value = v == "1";
                AddSetting(ReadBackText.T("X/Y as autofire", "X/Y als Dauerfeuer"), ConfigIni.AutofireXYHack ? on : off, value ? on : off, delegate { ConfigIni.AutofireXYHack = value; });
            }
            if (ConfigIni.ConsoleType == MainForm.ConsoleType.Famicom && Config.TryGetValue("clovercon_fc_start", out v))
            {
                var value = v == "1";
                AddSetting(ReadBackText.T("Start on the second controller", "Start am zweiten Controller"), ConfigIni.FcStart ? on : off, value ? on : off, delegate { ConfigIni.FcStart = value; });
            }
        }

        static string Combination(uint value)
        {
            return IsSnes ? ((SelectSnesButtonsForm.SnesButtons)value).ToString() : ((SelectNesButtonsForm.NesButtons)value).ToString();
        }

        public string SelectedGames
        {
            get
            {
                var codes = Games.Select(g => g.Code).ToList();
                if (Originals.Count > 0) codes.Insert(0, "default");
                return string.Join(";", codes.ToArray());
            }
        }

        /// <summary>Built-in games that are not in the menu. Without any built-in game the old list stays, the whole group is unticked then.</summary>
        public string HiddenGames
        {
            get
            {
                return Originals.Count == 0 ? ConfigIni.HiddenGames : string.Join(";", knownOriginals.Where(c => !Originals.Contains(c)).ToArray());
            }
        }
        #endregion

        #region Applying
        public void BackupPc()
        {
            var config = Path.Combine(Program.BaseDirectoryExternal, ConfigIni.ConfigDir);
            if (Directory.Exists(config))
                NesMiniApplication.DirectoryCopy(config, Path.Combine(PcDir, ConfigIni.ConfigDir), true);
        }

        /// <summary>Copies missing games to the PC. Replaced games are moved to the backup first, nothing gets lost.</summary>
        public void RestoreGames(bool replaceDifferent)
        {
            var gamesDir = NesMiniApplication.GamesDirectory;
            Directory.CreateDirectory(gamesDir);
            foreach (var game in replaceDifferent ? NewGames.Concat(DifferentGames) : NewGames)
            {
                var pc = Path.Combine(gamesDir, game.Code);
                string gameGenie = null;
                if (Directory.Exists(pc))
                {
                    var backup = Path.Combine(PcDir, Path.GetFileName(gamesDir));
                    Directory.CreateDirectory(backup);
                    var ggFile = Path.Combine(pc, NesMiniApplication.GameGenieFileName);
                    if (File.Exists(ggFile)) gameGenie = File.ReadAllText(ggFile);
                    Directory.Move(pc, Path.Combine(backup, game.Code));
                    if (gameGenie != null) // codes are already in the console's copy, so keep the clean game of the PC
                    {
                        NesMiniApplication.DirectoryCopy(Path.Combine(backup, game.Code), pc, true);
                        File.Copy(Path.Combine(game.Path, game.Code + ".desktop"), Path.Combine(pc, game.Code + ".desktop"), true);
                        continue;
                    }
                }
                NesMiniApplication.DirectoryCopy(game.Path, pc, true);
            }
        }

        public void ApplySelection()
        {
            var hidden = HiddenGames;
            ConfigIni.SelectedGames = SelectedGames;
            ConfigIni.HiddenGames = hidden;
        }

        public void ApplyFolders()
        {
            ConfigIni.FoldersMode = FoldersMode;
            ConfigIni.MaxGamesPerFolder = MaxGamesPerFolder;
            if (FoldersMode != NesMenuCollection.SplitStyle.Custom) return;
            var file = FoldersManagerForm.FoldersXmlPath;
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, FoldersXml());
        }
        #endregion
    }

    static class ReadBackText
    {
        public static bool German; // set on the GUI thread
        public static string T(string english, string german) { return German ? german : english; }
    }
}
