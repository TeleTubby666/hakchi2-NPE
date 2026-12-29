#if READBACK_TEST
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
namespace com.clusterrr.hakchi_gui
{
    public partial class MainForm
    {
        // Harness only. HAKCHI_FAKE_STEP: import = import the ROMs in roms\, build = write the menu tree a synchronisation would send, read = read back
        protected override void OnShown(EventArgs e)
        {
            var step = Environment.GetEnvironmentVariable("HAKCHI_FAKE_STEP");
            if (step == null) { base.OnShown(e); return; }
            try
            {
                if (step == "import")
                {
                    NesMiniApplication.ParentForm = this; NesMiniApplication.NeedPatch = false;
                    foreach (var rom in Directory.GetFiles("roms")) NesMiniApplication.Import(rom);
                    lastConsoleType = ConsoleType.Unknown; SyncConsoleType();
                }
                if (step == "build")
                {
                    var games = new NesMenuCollection();
                    foreach (ListViewItem g in listViewGames.CheckedItems)
                        if (g.Tag is NesMiniApplication) games.Add(g.Tag as NesMiniApplication);
                    foreach (NesDefaultGame g in checkedListBoxDefaultGames.CheckedItems) games.Add(g);
                    if (ConfigIni.FoldersMode == NesMenuCollection.SplitStyle.Custom) { new FoldersManagerForm(games, this); games.AddBack(); }
                    else games.Split(ConfigIni.FoldersMode, ConfigIni.MaxGamesPerFolder);
                    var w = new WorkerForm(this);
                    var flags = BindingFlags.NonPublic | BindingFlags.Instance;
                    var dir = Path.GetFullPath("sent"); Directory.CreateDirectory(dir);
                    typeof(WorkerForm).GetField("tempGamesDirectory", flags | BindingFlags.Static).SetValue(w, dir);
                    var originals = new Dictionary<string, string>();
                    typeof(WorkerForm).GetMethod("AddMenu", flags).Invoke(w, new object[] { games, originals, null });
                    File.WriteAllLines("originals.txt", originals.Select(o => o.Key + " " + o.Value).ToArray());
                    File.WriteAllLines("cfg.txt", ConfigIni.GetConfigDictionary().Select(o => string.Format("cfg_{0}='{1}'", o.Key, o.Value.Replace("'", "\\'"))).ToArray());
                }
                if (step == "read") ReadBackFromConsole();
                if (step == "read") File.WriteAllText("readback_mode.txt", FoldersModeItem(ConfigIni.FoldersMode).Text + " / " + ConfigIni.MaxGamesPerFolder);
                if (step == "menu") { settingsToolStripMenuItem.ShowDropDown(); return; }
                SaveConfig();
            }
            catch (Exception ex) { File.WriteAllText("readback_error.txt", ex.ToString()); }
            System.Diagnostics.Process.GetCurrentProcess().Kill();
        }
    }
}
#endif
