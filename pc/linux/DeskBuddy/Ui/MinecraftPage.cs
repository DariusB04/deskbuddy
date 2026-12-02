using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;

namespace DeskBuddy;

/// Ecranul MINECRAFT de pe placă: serverul de pe PC-ul ăsta (ca MinecraftPage.cs de pe Windows)
sealed class MinecraftPage : PageBase
{
    readonly TrayApp app;
    readonly TextBlock status = Ui.Label(""), players = Ui.Label(""), world = Ui.Note(""), rcon = Ui.Note(""), folderInfo = Ui.Note("");
    readonly MetricBar tps = new("TPS"), mspt = new("MSPT"), ram = new("RAM"), cpu = new("CPU");
    readonly TextBox folder = Ui.TextBox(420);
    readonly Button browse = Ui.Button(L.T("Alege...", "Browse...")), auto = Ui.Button(L.T("Automat", "Automatic"));
    readonly CheckBox events = Ui.Check(L.T("Anunță pe placă cine intră, iese sau moare pe server", "Show on the board who joins, leaves or dies on the server"));

    public MinecraftPage(TrayApp app) : base("Minecraft", L.T("Ecranul MINECRAFT de pe placă: serverul care rulează pe PC-ul ăsta.", "The MINECRAFT screen on the board: the server running on this PC."))
    {
        this.app = app;
        var now = AddCard(L.T("Acum", "Now"));
        now.Children.AddRange([status, tps, mspt, ram, cpu, players, world]);

        var srv = AddCard(L.T("Server", "Server"));
        srv.Children.Add(Ui.FieldLabel(L.T("Folderul serverului (cel cu server.properties); gol = îl găsesc după serverul pornit", "Server folder (the one with server.properties); empty = found from the running server")));
        folder.Text = app.Settings.McDir;
        srv.Children.Add(Ui.Row(folder, browse, auto));
        srv.Children.Add(folderInfo);
        srv.Children.Add(rcon);
        srv.Children.Add(Ui.Note(L.T("TPS-ul, MSPT-ul și ora din lume vin prin RCON (doar local): în server.properties pune enable-rcon=true și o parolă la rcon.password, apoi repornește serverul. Aplicația citește parola de acolo.",
                                     "TPS, MSPT and world time come over RCON (local only): in server.properties set enable-rcon=true and an rcon.password, then restart the server. The app reads the password from there.")));
        events.IsChecked = app.Settings.McEvents;
        events.IsCheckedChanged += (_, _) => { app.Settings.McEvents = events.IsChecked == true; app.Settings.Save(); };
        srv.Children.Add(events);

        folder.LostFocus += (_, _) => SaveFolder();
        folder.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; SaveFolder(); } };
        browse.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } sp) return;
            var r = await sp.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = L.T("Folderul serverului de Minecraft", "The Minecraft server folder") });
            if (r.Count > 0 && r[0].TryGetLocalPath() is { } path) { folder.Text = path; SaveFolder(); }
        };
        auto.Click += (_, _) => { folder.Text = ""; SaveFolder(); };
    }

    void SaveFolder()
    {
        string v = (folder.Text ?? "").Trim();
        if (v == app.Settings.McDir) return;
        app.Settings.McDir = v;
        app.Settings.Save();
    }

    public override void RefreshData()
    {
        var s = app.Minecraft;
        status.Text = MinecraftWatcher.StatusText(s, app.MinecraftError);
        status.Foreground = s?.Online == true ? Ui.Accent : Ui.Warn;
        double? t = s?.Online == true ? s.Tps : null, m = s?.Online == true ? s.Mspt : null;
        tps.Set(t is double a ? $"{a:0.0}" : "--", t is double a2 ? (float)(a2 / 20 * 100) : null, t switch { null => Ui.Muted, >= 18 => Ui.Accent, >= 15 => Ui.Warn, _ => Ui.Bad });
        mspt.Set(m is double b ? $"{b:0.0} ms" : "--", m is double b2 ? (float)Math.Min(100, b2 / 50 * 100) : null, m switch { null => Ui.Muted, < 40 => Ui.Accent, < 50 => Ui.Warn, _ => Ui.Bad });
        ram.Set(s?.RamGb is double r ? $"{r:0.0} GB" : "--", null, Ui.Accent);
        cpu.Set(s?.Cpu is double c ? $"{c:0}%" : "--", s?.Cpu is double c2 ? (float)c2 : null, Ui.Accent);
        players.Text = s != null ? MinecraftWatcher.PlayersText(s) : "";
        world.Text = s != null ? MinecraftWatcher.WorldText(s) : "";
        rcon.Text = MinecraftWatcher.RconText(s);
        rcon.Foreground = s?.RconError != null ? Ui.Warn : Ui.Muted;
        folderInfo.Text = s != null ? L.T("Folosesc: ", "Using: ") + s.Dir : "";
    }
}
