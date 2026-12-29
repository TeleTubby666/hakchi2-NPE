using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using com.clusterrr.hakchi_gui.Properties;

namespace com.clusterrr.hakchi_gui
{
    /// <summary>Shows the progress while the console is read.</summary>
    class ReadBackProgressForm : Form
    {
        readonly ReadBack readBack;
        readonly Label label = new Label();
        readonly ProgressBar bar = new ProgressBar();
        bool running = true;
        public Exception Error;

        public ReadBackProgressForm(ReadBack readBack)
        {
            this.readBack = readBack;
            Text = ReadBackText.T("Reading from the console", "Vom Mini zurücklesen");
            Font = SystemFonts.MessageBoxFont;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = MaximizeBox = ShowInTaskbar = ControlBox = false;
            ClientSize = new Size(420, 90);
            label.SetBounds(12, 12, 396, 34);
            label.Text = ReadBackText.T("Copying games and settings. The console is only read.", "Spiele und Einstellungen werden kopiert. Auf dem Mini wird nichts verändert.");
            bar.SetBounds(12, 54, 396, 22);
            bar.Style = ProgressBarStyle.Marquee;
            Controls.Add(label);
            Controls.Add(bar);
            Shown += delegate { new Thread(Work) { IsBackground = true }.Start(); };
            FormClosing += delegate (object sender, FormClosingEventArgs e) { e.Cancel = running; };
        }

        void Work()
        {
            try
            {
                readBack.Fetch(delegate (long done, long total)
                {
                    BeginInvoke(new Action(delegate
                    {
                        if (total <= 0) return;
                        bar.Style = ProgressBarStyle.Blocks;
                        bar.Value = (int)Math.Min(100, done * 100 / total);
                    }));
                });
                readBack.Compare();
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.Message + ex.StackTrace);
                Error = ex;
            }
            Invoke(new Action(delegate { running = false; Close(); }));
        }
    }

    /// <summary>Lists the differences and lets the user choose what to take over.</summary>
    class ReadBackResultForm : Form
    {
        public readonly CheckBox Replace = new CheckBox(), Selection = new CheckBox(), Folders = new CheckBox(), Settings = new CheckBox();

        public ReadBackResultForm(ReadBack r, string summary, string foldersMode)
        {
            Text = ReadBackText.T("Reading from the console: differences", "Vom Mini zurücklesen: Unterschiede");
            Font = SystemFonts.MessageBoxFont;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = MaximizeBox = ShowInTaskbar = false;
            ClientSize = new Size(620, 500);
            MinimumSize = new Size(560, 420);
            var box = new TextBox()
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Text = summary, TabStop = false,
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right, BackColor = SystemColors.Window
            };
            box.SetBounds(12, 12, 596, 300);
            Controls.Add(box);
            int y = 322;
            Add(Selection, ref y, true, true, ReadBackText.T("Tick exactly the games that are on the console", "Genau die Spiele ankreuzen, die auf dem Mini sind"));
            Add(Replace, ref y, r.DifferentGames.Count > 0, r.DifferentGames.Count > 0,
                ReadBackText.T("Replace games that differ with the console's version", "Abweichende Spiele durch die Fassung vom Mini ersetzen"));
            Add(Folders, ref y, r.FoldersDiffer, r.FoldersDiffer, ReadBackText.T("Folder mode as on the console: ", "Ordnermodus wie auf dem Mini: ") + foldersMode);
            Add(Settings, ref y, r.Settings.Count > 0, r.Settings.Count > 0, ReadBackText.T("Take over the settings", "Einstellungen übernehmen"));
            var ok = new Button() { Text = ReadBackText.T("Take over", "Übernehmen"), DialogResult = DialogResult.OK, Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
            ok.SetBounds(396, 460, 102, 28);
            var cancel = new Button() { Text = ReadBackText.T("Cancel", "Abbrechen"), DialogResult = DialogResult.Cancel, Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
            cancel.SetBounds(506, 460, 102, 28);
            Controls.Add(ok);
            Controls.Add(cancel);
            AcceptButton = ok;
            CancelButton = cancel;
            ActiveControl = ok;
        }

        void Add(CheckBox box, ref int y, bool enabled, bool value, string text)
        {
            box.Text = text;
            box.Checked = value;
            box.Enabled = enabled;
            box.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            int height = box == Folders ? 40 : 24; // names of the folder modes can need two lines
            box.SetBounds(14, y, 594, height);
            y += height + 4;
            Controls.Add(box);
        }
    }

    public partial class MainForm
    {
        void InitializeReadBack()
        {
            ReadBackText.German = Thread.CurrentThread.CurrentUICulture.TwoLetterISOLanguageName == "de";
            var item = new ToolStripMenuItem(ReadBackText.T("Read everything back from the console...", "Alles vom Mini zurücklesen..."));
            item.Name = "readBackToolStripMenuItem";
            item.Click += delegate { ReadBackFromConsole(); };
            foreach (var old in settingsToolStripMenuItem.DropDownItems.Find(item.Name, false)) // language change
                settingsToolStripMenuItem.DropDownItems.Remove(old);
            settingsToolStripMenuItem.DropDownItems.Add(item);
        }

        string ReadBackSummary(ReadBack r)
        {
            var s = new StringBuilder();
            Action<string> line = delegate (string l) { s.Append(l + "\r\n"); };
            Action<string, IEnumerable<string>> list = delegate (string title, IEnumerable<string> items)
            {
                var sorted = items.OrderBy(i => i).ToArray();
                line(title + " " + sorted.Length);
                foreach (var i in sorted) line("    " + i);
                line("");
            };
            line(ReadBackText.T("On the console: ", "Auf dem Mini: ") + r.Games.Count + ReadBackText.T(" own games, ", " eigene Spiele, ")
                + r.Originals.Count + ReadBackText.T(" built-in games, ", " vorinstallierte Spiele, ") + r.FolderCount + ReadBackText.T(" folders", " Ordner"));
            line("");
            list(ReadBackText.T("Missing on the PC, will be copied:", "Fehlen auf dem PC, werden kopiert:"), r.NewGames.Select(g => g.Name + "  (" + g.Code + ")"));
            list(ReadBackText.T("Different on the PC:", "Weichen auf dem PC ab:"), r.DifferentGames.Select(g => g.Name + "  (" + g.Code + ")"));

            var consoleCodes = r.SelectedGames.Split(';');
            var hidden = r.HiddenGames.Split(';');
            var tick = new List<string>();
            var untick = new List<string>();
            var known = new List<string>();
            foreach (ListViewItem item in listViewGames.Items)
            {
                var code = item.Tag is NesMiniApplication ? (item.Tag as NesMiniApplication).Code : "default";
                known.Add(code);
                if (item.Checked != consoleCodes.Contains(code)) (item.Checked ? untick : tick).Add(item.Text);
            }
            if (consoleCodes.Contains("default"))
                for (int i = 0; i < checkedListBoxDefaultGames.Items.Count; i++)
                {
                    var game = checkedListBoxDefaultGames.Items[i] as NesDefaultGame;
                    bool now = checkedListBoxDefaultGames.GetItemChecked(i);
                    if (now == hidden.Contains(game.Code)) (now ? untick : tick).Add(game.Name);
                }
            list(ReadBackText.T("On the console but not ticked:", "Auf dem Mini, aber nicht angekreuzt:"), tick);
            list(ReadBackText.T("Ticked but not on the console (will be unticked, stays on the PC):", "Angekreuzt, aber nicht auf dem Mini (Häkchen geht weg, Spiel bleibt auf dem PC):"), untick);
            list(ReadBackText.T("Different settings:", "Abweichende Einstellungen:"), r.Settings.Select(x => x.Name + ": " + x.Old + " -> " + x.New));
            if (r.Skipped.Count > 0) list(ReadBackText.T("Could not be read, please report:", "Nicht lesbar, bitte melden:"), r.Skipped);
            return s.ToString();
        }

        ToolStripMenuItem FoldersModeItem(NesMenuCollection.SplitStyle mode)
        {
            switch ((byte)mode)
            {
                case 0: return disablePagefoldersToolStripMenuItem;
                case 2: return automaticToolStripMenuItem;
                case 3: return automaticOriginalToolStripMenuItem;
                case 4: return pagesToolStripMenuItem;
                case 5: return pagesOriginalToolStripMenuItem;
                case 6: return foldersToolStripMenuItem;
                case 7: return foldersOriginalToolStripMenuItem;
                case 8: return foldersSplitByFirstLetterToolStripMenuItem;
                case 9: return foldersSplitByFirstLetterOriginalToolStripMenuItem;
                default: return customToolStripMenuItem;
            }
        }

        // SyncConsoleType does not update these ticks
        void ShowFoldersMode()
        {
            foreach (var item in pagesfoldersTypeToolStripMenuItem.DropDownItems)
                if (item is ToolStripMenuItem && item != maximumGamesPerFolderToolStripMenuItem)
                    (item as ToolStripMenuItem).Checked = item == FoldersModeItem(ConfigIni.FoldersMode);
            foreach (ToolStripMenuItem item in maximumGamesPerFolderToolStripMenuItem.DropDownItems)
                item.Checked = (byte)item.Tag == ConfigIni.MaxGamesPerFolder;
        }

        void ReadBackFromConsole()
        {
            try
            {
#if !READBACK_TEST
                if (!WaitingClovershellForm.WaitForDevice(this)) return;
#endif
                SaveConfig(); // the state shown now is the one that gets compared and backed up
                var readBack = new ReadBack((from NesDefaultGame g in checkedListBoxDefaultGames.Items select g));
                using (var progress = new ReadBackProgressForm(readBack))
                {
                    progress.ShowDialog(this);
                    if (progress.Error != null) throw progress.Error;
                }
                using (var form = new ReadBackResultForm(readBack, ReadBackSummary(readBack), FoldersModeItem(readBack.FoldersMode).Text))
                {
#if READBACK_TEST
                    ReadBackTest(form);
#endif
                    if (form.ShowDialog(this) != DialogResult.OK) return;
                    readBack.BackupPc();
                    try
                    {
                        readBack.RestoreGames(form.Replace.Checked);
                        if (form.Settings.Checked) foreach (var setting in readBack.Settings) setting.Apply();
                        if (form.Folders.Checked) readBack.ApplyFolders();
                        if (form.Selection.Checked) readBack.ApplySelection();
                        ConfigIni.Save();
                    }
                    finally
                    {
                        // Show the new state
                        lastConsoleType = ConsoleType.Unknown;
                        SyncConsoleType();
                        ShowFoldersMode();
                    }
                }
#if READBACK_TEST
                if (Environment.GetEnvironmentVariable("HAKCHI_FAKE_AUTO") != null) return;
#endif
                MessageBox.Show(this, ReadBackText.T("Done. Please check the list before you synchronise. The former state and a copy of the console are in:\r\n\r\n",
                    "Fertig. Bitte prüfe die Liste, bevor du synchronisierst. Der alte Stand und eine Kopie vom Mini liegen hier:\r\n\r\n") + readBack.WorkDir,
                    Resources.Wow, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.Message + ex.StackTrace);
#if READBACK_TEST
                File.WriteAllText("readback_error.txt", ex.ToString());
#endif
                MessageBox.Show(this, ex.Message, Resources.Error, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

#if READBACK_TEST
        // Harness only: draws the dialog to a file and presses the button
        void ReadBackTest(ReadBackResultForm form)
        {
            if (Environment.GetEnvironmentVariable("HAKCHI_FAKE_AUTO") == null) return;
            var timer = new System.Windows.Forms.Timer() { Interval = 2500, Enabled = true };
            timer.Tick += delegate
            {
                timer.Enabled = false;
                foreach (Control c in form.Controls) if (c is TextBox) File.WriteAllText("readback_summary.txt", c.Text);
                form.DialogResult = DialogResult.OK;
            };
        }
#endif
    }
}
