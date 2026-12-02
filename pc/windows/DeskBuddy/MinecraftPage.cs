namespace DeskBuddy;

/// Ecranul MINECRAFT de pe placă: serverul de pe PC-ul ăsta (vezi MinecraftWatcher)
sealed class MinecraftPage : Page
{
    readonly TrayApp app;
    readonly Label status = Theme.Label("");
    readonly MetricBar tps = new("TPS"), mspt = new("MSPT"), ram = new("RAM"), cpu = new("CPU");
    readonly Label players = Theme.Label(""), world = Note(""), rcon = Note("");
    readonly TextBox folder = Theme.TextBox();
    readonly Button browse = Theme.Button(L.T("Alege...", "Browse...")), auto = Theme.Button(L.T("Automat", "Automatic"));
    readonly Label folderInfo = Note("");
    readonly CheckBox events = Theme.Check(L.T("Anunță pe placă cine intră, iese sau moare pe server", "Show on the board who joins, leaves or dies on the server"));

    public MinecraftPage(TrayApp app) : base("Minecraft", L.T("Ecranul MINECRAFT de pe placă: serverul care rulează pe PC-ul ăsta.", "The MINECRAFT screen on the board: the server running on this PC."))
    {
        this.app = app;
        var now = AddCard(L.T("Acum", "Now"));
        now.Controls.AddRange([status, tps, mspt, ram, cpu, players, world]);

        var srv = AddCard(L.T("Server", "Server"));
        srv.Controls.Add(Theme.FieldLabel(L.T("Folderul serverului (cel cu server.properties); gol = îl găsesc după serverul pornit", "Server folder (the one with server.properties); empty = found from the running server")));
        folder.Width = 420;
        folder.Text = app.Settings.McDir;
        srv.Controls.Add(Theme.Row(folder, browse, auto));
        srv.Controls.Add(folderInfo);
        srv.Controls.Add(rcon);
        srv.Controls.Add(Note(L.T("TPS-ul, MSPT-ul și ora din lume vin prin RCON (doar local): în server.properties pune enable-rcon=true și o parolă la rcon.password, apoi repornește serverul. Aplicația citește parola de acolo.",
                                  "TPS, MSPT and world time come over RCON (local only): in server.properties set enable-rcon=true and an rcon.password, then restart the server. The app reads the password from there.")));
        events.Checked = app.Settings.McEvents;
        events.CheckedChanged += (_, _) => { app.Settings.McEvents = events.Checked; app.Settings.Save(); };
        srv.Controls.Add(events);

        folder.Leave += (_, _) => SaveFolder();
        folder.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; SaveFolder(); } };
        browse.Click += (_, _) =>
        {
            using var d = new FolderBrowserDialog { SelectedPath = folder.Text, Description = L.T("Folderul serverului de Minecraft", "The Minecraft server folder") };
            if (d.ShowDialog(FindForm()) == DialogResult.OK) { folder.Text = d.SelectedPath; SaveFolder(); }
        };
        auto.Click += (_, _) => { folder.Text = ""; SaveFolder(); };
    }

    void SaveFolder()
    {
        string v = folder.Text.Trim();
        if (v == app.Settings.McDir) return;
        app.Settings.McDir = v;
        app.Settings.Save();
    }

    public override void RefreshData()
    {
        var s = app.Minecraft;
        status.Text = MinecraftWatcher.StatusText(s, app.MinecraftError);
        status.ForeColor = s?.Online == true ? Theme.Accent : Theme.Warn;
        double? t = s?.Online == true ? s.Tps : null, m = s?.Online == true ? s.Mspt : null;
        tps.Set(t is double a ? $"{a:0.0}" : "--", t is double a2 ? (float)(a2 / 20 * 100) : null, t switch { null => Theme.Muted, >= 18 => Theme.Accent, >= 15 => Theme.Warn, _ => Theme.Bad });
        mspt.Set(m is double b ? $"{b:0.0} ms" : "--", m is double b2 ? (float)Math.Min(100, b2 / 50 * 100) : null, m switch { null => Theme.Muted, < 40 => Theme.Accent, < 50 => Theme.Warn, _ => Theme.Bad });
        ram.Set(s?.RamGb is double r ? $"{r:0.0} GB" : "--", null, Theme.Accent);
        cpu.Set(s?.Cpu is double c ? $"{c:0}%" : "--", s?.Cpu is double c2 ? (float)c2 : null, Theme.Accent);
        players.Text = s != null ? MinecraftWatcher.PlayersText(s) : "";
        world.Text = s != null ? MinecraftWatcher.WorldText(s) : "";
        rcon.Text = MinecraftWatcher.RconText(s);
        rcon.ForeColor = s?.RconError != null ? Theme.Warn : Theme.Muted;
        folderInfo.Text = s != null ? L.T("Folosesc: ", "Using: ") + s.Dir : "";
    }
}
