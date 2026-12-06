using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace DeskBuddy;

static class PhoneQr
{
    public static Bitmap QrImage(string url)
    {
        using var ms = new MemoryStream(Qr.Png(url, 6));
        return new Bitmap(ms);
    }
}

/// Telefonul sau tableta ca ecran (ca PhonePage.cs de pe Windows): unde merg datele, codul QR, adresa
sealed class PhonePage : PageBase
{
    readonly TrayApp app;
    readonly List<(RadioButton R, DisplayMode M)> radios = [];
    readonly TextBlock status = Ui.Label("");
    readonly Image qr = new() { Width = 230, Height = 230, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 8) };
    readonly TextBox url = Ui.TextBox(420);
    readonly Button copy = Ui.Button(L.T("Copiază adresa", "Copy address")), open = Ui.Button(L.T("Deschide pe PC", "Open on the PC")),
                    renew = Ui.Button(L.T("Cod nou", "New code"));
    readonly StackPanel phoneBody = new() { Spacing = 2 };
    string? shownUrl;

    public PhonePage(TrayApp app) : base(L.T("Telefon", "Phone"), L.T("Vezi datele PC-ului pe un telefon sau pe o tabletă, cu sau fără placa DeskBuddy.", "See the PC's data on a phone or a tablet, with or without the DeskBuddy board."))
    {
        this.app = app;
        var where = AddCard(L.T("Unde vezi datele", "Where you see the data"));
        foreach (var (mode, title, text) in PhoneTexts.Modes)
        {
            var r = new RadioButton { Content = title, Foreground = Ui.Fg, GroupName = "display", IsChecked = app.Settings.Display == mode, Margin = new Thickness(0, 4, 0, 0) };
            r.IsCheckedChanged += (_, _) => { if (r.IsChecked == true && app.Settings.Display != mode) app.SetDisplay(mode); };
            radios.Add((r, mode));
            var note = Ui.Note(text);
            note.Margin = new Thickness(28, 0, 0, 4);
            where.Children.Add(r);
            where.Children.Add(note);
        }

        var card = AddCard(L.T("Telefon sau tabletă", "Phone or tablet"));
        card.Children.Add(status);
        card.Children.Add(phoneBody);
        phoneBody.Children.Add(Ui.Note(L.T("Scanează codul cu camera telefonului:", "Scan the code with the phone's camera:")));
        phoneBody.Children.Add(new Border { Background = Brushes.White, Child = qr, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(0) });
        url.IsReadOnly = true;
        phoneBody.Children.Add(url);
        phoneBody.Children.Add(Ui.Row(copy, open, renew));
        phoneBody.Children.Add(Ui.Note(PhoneTexts.HowTo));
        phoneBody.Children.Add(Ui.Note(PhoneTexts.Firewall));
        phoneBody.Children.Add(Ui.Note(L.T("„Cod nou” face ca telefoanele conectate până acum să nu mai primească date, până scanezi din nou.", "“New code” stops the phones connected so far from getting data until you scan again.")));

        copy.Click += async (_, _) => { if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb && url.Text is { Length: > 0 } t) await cb.SetTextAsync(t); };
        open.Click += (_, _) => { if (url.Text is { Length: > 0 } t) Ui.Open(t); };
        renew.Click += (_, _) => { app.NewPhoneToken(); RefreshData(); };
    }

    public override void RefreshData()
    {
        foreach (var (r, m) in radios) if (m == app.Settings.Display && r.IsChecked != true) r.IsChecked = true;
        bool on = app.Settings.Display != DisplayMode.Board;
        status.Text = PhoneTexts.Status(app);
        status.Foreground = !on ? Ui.Muted : app.Phone.Error != null ? Ui.Bad : app.Phone.Clients > 0 ? Ui.Accent : Ui.Fg;
        phoneBody.IsVisible = on;
        if (!on) return;
        string u = app.Phone.Urls().FirstOrDefault() ?? "";
        url.Text = u;
        if (u != shownUrl && u.Length > 0) { shownUrl = u; qr.Source = PhoneQr.QrImage(u); }
    }
}

/// prima pornire: placa / telefonul / amândouă; la telefon arată și codul QR (ca SetupForm de pe Windows)
sealed class SetupWindow : Window
{
    readonly TrayApp app;
    readonly StackPanel stack = new() { Margin = new Thickness(28, 24), Spacing = 8, Width = 480 };

    public SetupWindow(TrayApp app)
    {
        this.app = app;
        Title = "DeskBuddy";
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Ui.Bg;
        Icon = Icons.Window(Ui.AccentC);
        Content = stack;
        Choose();
    }

    void Choose()
    {
        stack.Children.Clear();
        stack.Children.Add(new TextBlock { Text = L.T("Bine ai venit la DeskBuddy", "Welcome to DeskBuddy"), FontSize = 24, FontWeight = FontWeight.SemiBold, Foreground = Ui.Fg });
        stack.Children.Add(new TextBlock { Text = L.T("Pe ce vrei să vezi datele PC-ului? Poți schimba oricând, din pagina Telefon.", "Where do you want to see the PC's data? You can change it any time on the Phone page."), Foreground = Ui.Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        foreach (var (mode, title, text) in PhoneTexts.Modes)
        {
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 15 });
            content.Children.Add(new TextBlock { Text = text, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Opacity = 0.8 });
            var b = Ui.Button("", primary: mode == DisplayMode.Board);
            b.Content = content;
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            b.HorizontalContentAlignment = HorizontalAlignment.Left;
            b.Padding = new Thickness(14, 10);
            b.Click += (_, _) => { app.SetDisplay(mode); if (mode == DisplayMode.Board) Close(); else ShowQr(); };
            stack.Children.Add(b);
        }
    }

    void ShowQr()
    {
        stack.Children.Clear();
        stack.Children.Add(new TextBlock { Text = L.T("Scanează codul cu telefonul", "Scan the code with your phone"), FontSize = 24, FontWeight = FontWeight.SemiBold, Foreground = Ui.Fg });
        string u = app.Phone.Urls().FirstOrDefault() ?? "";
        if (u.Length > 0)
            stack.Children.Add(new Border { Background = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left, Child = new Image { Source = PhoneQr.QrImage(u), Width = 260, Height = 260 } });
        var box = Ui.TextBox(480);
        box.IsReadOnly = true;
        box.Text = u.Length > 0 ? u : L.T("PC-ul nu e conectat la nicio rețea.", "The PC isn't connected to any network.");
        stack.Children.Add(box);
        stack.Children.Add(Ui.Note(PhoneTexts.HowTo));
        stack.Children.Add(Ui.Note(PhoneTexts.Firewall));
        var done = Ui.Button(L.T("Gata", "Done"), primary: true);
        done.Click += (_, _) => Close();
        stack.Children.Add(done);
    }
}
