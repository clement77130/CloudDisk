using CloudDisk.Core;

namespace CloudDisk.App;

/// <summary>Messages et formats destinés à l'utilisateur.</summary>
static class Texts
{
    public static string Error(Exception e) => (e as CloudDiskException)?.Code switch
    {
        Err.BadCode => "Ce code est incorrect, ou il a déjà été utilisé. Demandez un nouveau code au propriétaire.",
        Err.Expired => "Ce code a expiré ou a été annulé. Demandez un nouveau code au propriétaire.",
        Err.TooMany => "Trop d'essais avec un mauvais code. Patientez 5 minutes, puis réessayez.",
        Err.Refused => "Le propriétaire a refusé la demande.",
        Err.NoAnswer => "Le propriétaire n'a pas répondu. Vérifiez qu'il est devant son ordinateur, puis réessayez.",
        Err.NotAuthorized => "Vous n'êtes plus autorisé à accéder à cet ordinateur. Demandez un nouveau code au propriétaire.",
        Err.Impostor => "Cet ordinateur n'est pas celui attendu. Par sécurité, la connexion a été coupée.",
        Err.Offline => "Ordinateur introuvable. Vérifiez le code, que le partage est activé et que les deux ordinateurs sont sur le même réseau. Si l'autre ordinateur affiche une alerte « réseau public », suivez-la.",
        Err.Denied => "Vous n'avez pas l'autorisation de faire cette action.",
        Err.NotFound => "Cet élément n'existe plus sur l'ordinateur distant.",
        Err.Exists => "Un élément porte déjà ce nom.",
        Err.Busy => "Ce fichier est utilisé par un logiciel sur l'ordinateur distant. Réessayez plus tard.",
        Err.BadPath => "Ce nom contient des caractères interdits, ou cet élément mène hors du dossier partagé.",
        Err.Changed => "Le fichier a été modifié pendant la copie. Réessayez.",
        Err.Full => "Il n'y a plus assez de place sur l'ordinateur distant.",
        Err.NotEmpty => "Ce dossier n'est pas vide.",
        Err.BadUpdate => "La mise à jour reçue n'est pas authentique. Par sécurité, elle a été refusée.",
        Err.NoUpdateServer => "La recherche de mise à jour a échoué. Vérifiez votre connexion Internet, puis réessayez.",
        _ when e is UnauthorizedAccessException => "Windows refuse l'écriture dans ce dossier. Choisissez-en un autre.",
        _ when e is IOException { HResult: unchecked((int)0x80070070) } => "Il n'y a plus assez de place sur votre disque.",
        _ => "L'action n'a pas pu se terminer. Réessayez.",
    };

    /// <summary>Résultat du test de vitesse, en octets par seconde.</summary>
    public static string Speed(double network, double disk, bool wireless)
    {
        var slowest = disk > 0 ? Math.Min(network, disk) : network;
        return $"Liaison entre les deux PC : {Size((long)network)}/s ({(wireless ? "Wi-Fi" : "sans Wi-Fi")} de ce côté)\n"
            + $"Disque de cet ordinateur : {(disk > 0 ? Size((long)disk) + "/s" : "non mesuré")}\n\n"
            + $"Copier 100 Go prendrait environ {Duration(100L * 1024 * 1024 * 1024 / Math.Max(slowest, 1))}, souvent moins : CloudDisk compresse les données quand c'est utile.\n\n"
            + (disk > 0 && disk < network ? "Ce qui limite : le disque de cet ordinateur."
                : "Ce qui limite : la liaison. " + (wireless ? "Un câble réseau entre les deux PC serait nettement plus rapide." : "Si l'autre PC est en Wi-Fi, reliez-le aussi par câble."))
            + "\n\nLe disque de l'autre ordinateur n'est pas mesuré.";
    }

    public static string Size(long bytes)
    {
        string[] units = ["octets", "Ko", "Mo", "Go", "To"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes} octets" : $"{value:0.#} {units[unit]}";
    }

    public static string Duration(double seconds) => seconds switch
    {
        < 60 => $"{Math.Max(1, (int)seconds)} s",
        < 3600 => $"{(int)seconds / 60} min {(int)seconds % 60} s",
        _ => $"{(int)seconds / 3600} h {(int)seconds % 3600 / 60} min",
    };

    public static readonly (Rights Rights, string Label)[] RightsLevels =
    [
        (Rights.None, "Aucun accès"),
        (Rights.Read, "Lecture seule"),
        (Rights.Read | Rights.Write, "Lecture et écriture"),
        (Rights.Read | Rights.Delete, "Lecture et suppression"),
        (Rights.Full, "Gestion complète"),
    ];
}
