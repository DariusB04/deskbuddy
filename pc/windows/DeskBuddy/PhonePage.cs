namespace DeskBuddy;

static class PhoneQr
{
    public static Image? QrImage(string url)
    {
        using var ms = new MemoryStream(Qr.Png(url, 6));
        return Image.FromStream(ms);
    }
}

/// Telefonul sau tableta ca ecran: unde merg datele, codul QR, adresa
sealed class PhonePage : Page
{
    readonly TrayApp app;
    readonly List<RadioButton> radios = [];
    readonly Label status = Theme.Label("");
    readonly PictureBox qr = new() { SizeMode = PictureBoxSizeMode.Zoom, Width = 230, Height = 230, BackColor = Color.White, Margin = new Padding(0, 6, 0, 8) };
    readonly TextBox url = Theme.TextBox();
    readonly Button copy = Theme.Button(L.T("Copiază adresa", "Copy address")), open = Theme.Button(L.T("Deschide pe PC", "Open on the PC")),
                    renew = Theme.Button(L.T("Cod nou", "New code"));
    readonly Card phoneCard;
    string? shownUrl;

    public PhonePage(TrayApp app) : base(L.T("Telefon", "Phone"), L.T("Vezi datele PC-ului pe un telefon sau pe o tabletă, cu sau fără placa DeskBuddy.", "See the PC's data on a phone or a tablet, with or without the DeskBuddy board."))
    {
        this.app = app;
        var where = AddCard(L.T("Unde vezi datele", "Where you see the data"));
        foreach (var (mode, title, text) in PhoneTexts.Modes)
        {
            var r = new RadioButton { Text = title, AutoSize = true, Font = Theme.Body, ForeColor = Theme.Fg, FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand, Margin = new Padding(0, 6, 0, 0), Tag = mode };
            r.Checked = app.Settings.Display == mode;
            r.CheckedChanged += (_, _) => { if (r.Checked && app.Settings.Display != mode) app.SetDisplay(mode); };
            radios.Add(r);
            var note = Note(text);
            note.Margin = new Padding(18, 0, 0, 4);
            where.Controls.Add(r);
            where.Controls.Add(note);
        }

        phoneCard = AddCard(L.T("Telefon sau tabletă", "Phone or tablet"));
        phoneCard.Controls.Add(status);
        phoneCard.Controls.Add(Note(L.T("Scanează codul cu camera telefonului:", "Scan the code with the phone's camera:")));
        phoneCard.Controls.Add(qr);
        url.ReadOnly = true;
        url.Width = 420;
        phoneCard.Controls.Add(url);
        phoneCard.Controls.Add(Theme.Row(copy, open, renew));
        phoneCard.Controls.Add(Note(PhoneTexts.HowTo));
        phoneCard.Controls.Add(Note(PhoneTexts.Firewall));
        phoneCard.Controls.Add(Note(L.T("„Cod nou” face ca telefoanele conectate până acum să nu mai primească date, până scanezi din nou.", "“New code” stops the phones connected so far from getting data until you scan again.")));

        copy.Click += (_, _) => { if (url.Text.Length > 0) Clipboard.SetText(url.Text); };
        open.Click += (_, _) => { if (url.Text.Length > 0) Open(url.Text); };
        renew.Click += (_, _) => { app.NewPhoneToken(); RefreshData(); };
    }

    public override void RefreshData()
    {
        foreach (var r in radios) if ((DisplayMode)r.Tag! == app.Settings.Display && !r.Checked) r.Checked = true;
        bool on = app.Settings.Display != DisplayMode.Board;
        status.Text = PhoneTexts.Status(app);
        status.ForeColor = !on ? Theme.Muted : app.Phone.Error != null ? Theme.Bad : app.Phone.Clients > 0 ? Theme.Accent : Theme.Fg;
        for (int i = 1; i < phoneCard.Controls.Count; i++)        // 0 = titlul cardului
            if (phoneCard.Controls[i] != status) phoneCard.Controls[i].Visible = on;
        if (!on) return;
        string u = app.Phone.Urls().FirstOrDefault() ?? "";
        url.Text = u;
        if (u != shownUrl && u.Length > 0)
        {
            shownUrl = u;
            var old = qr.Image;
            qr.Image = PhoneQr.QrImage(u);
            old?.Dispose();
        }
    }
}

/// prima pornire: pe ce vede userul datele (placa / telefonul / amândouă); la telefon arată și codul QR
sealed class SetupForm : Form
{
    readonly TrayApp app;
    readonly FlowLayoutPanel stack = new() { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, BackColor = Theme.Bg, Padding = new Padding(28, 22, 28, 18), Margin = new Padding(0) };

    public SetupForm(TrayApp app)
    {
        this.app = app;
        Text = "DeskBuddy";
        Icon = app.WindowIcon;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Theme.Bg;
        ForeColor = Theme.Fg;
        Font = Theme.Body;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Controls.Add(stack);
        Choose();
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Theme.DarkTitleBar(Handle); }

    void Choose()
    {
        stack.Controls.Clear();
        stack.Controls.Add(Theme.Label(L.T("Bine ai venit la DeskBuddy", "Welcome to DeskBuddy"), Theme.Title));
        var q = Theme.Label(L.T("Pe ce vrei să vezi datele PC-ului? Poți schimba oricând, din pagina Telefon.", "Where do you want to see the PC's data? You can change it any time on the Phone page."), Theme.Body, Theme.Muted);
        q.MaximumSize = new Size(520, 0);
        q.Margin = new Padding(0, 0, 0, 14);
        stack.Controls.Add(q);
        foreach (var (mode, title, text) in PhoneTexts.Modes)
        {
            var b = Theme.Button(title + "\n" + text, primary: mode == DisplayMode.Board);
            b.AutoSize = false;
            b.Size = new Size(520, 68);
            b.TextAlign = ContentAlignment.MiddleLeft;
            b.Padding = new Padding(14, 4, 10, 4);
            b.Margin = new Padding(0, 0, 0, 10);
            b.Click += (_, _) =>
            {
                app.SetDisplay(mode);
                if (mode == DisplayMode.Board) Close(); else ShowQr();
            };
            stack.Controls.Add(b);
        }
    }

    void ShowQr()
    {
        stack.Controls.Clear();
        stack.Controls.Add(Theme.Label(L.T("Scanează codul cu telefonul", "Scan the code with your phone"), Theme.Title));
        string u = app.Phone.Urls().FirstOrDefault() ?? "";
        var pic = new PictureBox { SizeMode = PictureBoxSizeMode.Zoom, Width = 260, Height = 260, BackColor = Color.White, Margin = new Padding(0, 8, 0, 8) };
        if (u.Length > 0) pic.Image = PhoneQr.QrImage(u);
        stack.Controls.Add(pic);
        var box = Theme.TextBox();
        box.ReadOnly = true;
        box.Width = 520;
        box.Text = u.Length > 0 ? u : L.T("PC-ul nu e conectat la nicio rețea.", "The PC isn't connected to any network.");
        stack.Controls.Add(box);
        foreach (var t in new[] { PhoneTexts.HowTo, PhoneTexts.Firewall })
        {
            var n = Theme.Label(t, Theme.Small, Theme.Muted);
            n.MaximumSize = new Size(520, 0);
            stack.Controls.Add(n);
        }
        var done = Theme.Button(L.T("Gata", "Done"), primary: true);
        done.Click += (_, _) => Close();
        stack.Controls.Add(done);
        AcceptButton = done;
    }
}
