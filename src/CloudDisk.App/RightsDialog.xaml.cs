using System.Windows;
using CloudDisk.Core;

namespace CloudDisk.App;

/// <summary>Choix des droits d'un appareil, dossier par dossier. Sert aussi à accepter une demande.</summary>
public partial class RightsDialog : Window
{
    public sealed class Row(Share share, Rights rights)
    {
        public string Id => share.Id;
        public string Name => share.Name;
        public IEnumerable<string> Levels { get; } = Texts.RightsLevels.Select(l => l.Label).ToList();
        public int Level { get; set; } = Math.Max(0, Array.FindIndex(Texts.RightsLevels, l => l.Rights == rights));
    }

    readonly List<Row> _rows;

    public Dictionary<string, Rights> Result => _rows.ToDictionary(r => r.Id, r => Texts.RightsLevels[r.Level].Rights);

    public RightsDialog(string deviceName, Dictionary<string, Rights> current, bool isRequest)
    {
        InitializeComponent();
        _rows = App.Config.Read(d => d.Shares.Select(s => new Row(s, current.GetValueOrDefault(s.Id, Rights.Read))).ToList());
        Folders.ItemsSource = _rows;
        if (isRequest)
        {
            Heading.Text = $"« {deviceName} » demande l'accès à vos fichiers";
            Body.Text = "N'acceptez que si vous avez vous-même donné le code à cette personne. Vous pourrez changer d'avis à tout moment.";
            Yes.Content = "Accepter";
            No.Content = "Refuser";
        }
        else
        {
            Heading.Text = $"Droits de « {deviceName} »";
            Body.Text = "Les changements s'appliquent immédiatement.";
        }
        // Pas de bouton par défaut pour une demande : la touche Entrée ne doit pas l'accepter par accident.
        Yes.IsDefault = !isRequest;
        if (_rows.Count == 0) Body.Text += "\n\nVous ne partagez aucun dossier pour le moment.";
    }

    void OnYes(object sender, RoutedEventArgs e) => DialogResult = true;
}
