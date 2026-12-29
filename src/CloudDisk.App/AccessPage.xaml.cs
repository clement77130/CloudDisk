using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using CloudDisk.Core;

namespace CloudDisk.App;

public partial class AccessPage : UserControl
{
    CancellationTokenSource? _connecting;

    public AccessPage()
    {
        InitializeComponent();
        Loaded += (_, _) => { RefreshKnown(); Code.Focus(); };
        Unloaded += (_, _) => _connecting?.Cancel();
    }

    void RefreshKnown()
    {
        var known = App.Config.Read(d => d.KnownHosts.ToList());
        Known.ItemsSource = known;
        KnownCard.Visibility = known.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void OnCodeChanged(object sender, TextChangedEventArgs e)
    {
        var raw = AccessCode.Normalize(Code.Text);
        // Ajoute les tirets pendant la frappe, sans gêner une correction au milieu du code.
        if (raw is { Length: <= 12 } && Code.CaretIndex == Code.Text.Length && e.Changes.Any(c => c.AddedLength > 0))
        {
            var formatted = string.Join('-', raw.Chunk(4).Select(c => new string(c)));
            if (formatted != Code.Text)
            {
                Code.Text = formatted;
                Code.CaretIndex = formatted.Length;
            }
        }
        Connect.IsEnabled = raw is { Length: 12 } && _connecting is null;
        ShowProblem(raw is null ? "Le code contient seulement des lettres et des chiffres." : raw.Length > 12 ? "Ce code est trop long : il comporte 12 caractères." : null);
    }

    void ShowProblem(string? text)
    {
        Problem.Text = text;
        Problem.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    async void OnConnect(object sender, RoutedEventArgs e)
    {
        IPEndPoint? address = null;
        if (Address.Text.Trim() is { Length: > 0 } text)
        {
            if (!IPEndPoint.TryParse(text, out address) || address.AddressFamily != AddressFamily.InterNetwork || !Discovery.IsLocal(address.Address))
            {
                ShowProblem("L'adresse saisie n'est pas valable. Elle ressemble à 192.168.1.20.");
                return;
            }
            if (address.Port == 0) address.Port = HostService.PreferredPort;
        }
        var typed = Code.Text;
        await ConnectAsync(async ct =>
        {
            var code = await Task.Run(() => AccessCode.Parse(typed), ct) ?? throw new CloudDiskException(Err.BadCode);
            return await RemotePc.PairAsync(App.Identity, App.Config.Read(d => d.DeviceName), code, address,
                () => Dispatcher.BeginInvoke(() => Status.Text = "Code correct. En attente de l'accord du propriétaire…"), ct);
        });
    }

    async void OnResume(object sender, RoutedEventArgs e)
    {
        var known = (KnownHost)((Button)sender).DataContext;
        await ConnectAsync(ct => RemotePc.ResumeAsync(App.Identity, known, ct));
    }

    async Task ConnectAsync(Func<CancellationToken, Task<RemotePc>> open)
    {
        if (_connecting is not null) return;
        using var cancel = _connecting = new CancellationTokenSource();
        ShowProblem(null);
        Status.Text = "Recherche de l'ordinateur…";
        Busy.Visibility = Visibility.Visible;
        Connect.IsEnabled = Known.IsEnabled = false;
        try
        {
            var pc = await open(cancel.Token);
            if (cancel.IsCancellationRequested) { await pc.DisposeAsync(); return; }
            Remember(pc.Host);
            App.Shell!.OpenExplorer(pc);
        }
        catch (OperationCanceledException) { }
        catch (CloudDiskException error) { ShowProblem(Texts.Error(error)); }
        finally
        {
            _connecting = null;
            Busy.Visibility = Visibility.Collapsed;
            Known.IsEnabled = true;
            Connect.IsEnabled = AccessCode.Normalize(Code.Text) is { Length: 12 };
        }
    }

    public static void Remember(KnownHost host) => App.Config.Update(d =>
    {
        d.KnownHosts.RemoveAll(h => h.Fingerprint == host.Fingerprint);
        d.KnownHosts.Insert(0, host);
    });

    void OnCancel(object sender, RoutedEventArgs e) => _connecting?.Cancel();

    void OnForget(object sender, RoutedEventArgs e)
    {
        var known = (KnownHost)((Button)sender).DataContext;
        App.Config.Update(d => d.KnownHosts.RemoveAll(h => h.Fingerprint == known.Fingerprint));
        RefreshKnown();
    }
}
