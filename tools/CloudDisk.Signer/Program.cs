using System.Security.Cryptography;
using CloudDisk.Core;

// Outil de l'éditeur : signe les versions publiées. La clé privée ne quitte ce PC que par « sauvegarder ».
// Elle est protégée par DPAPI, donc illisible après une réinstallation de Windows : la sauvegarde est indispensable.

var keyFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".clouddisk", "cle-de-signature.bin");
var protection = new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000);

switch (args)
{
    case ["publique"]:
        using (var key = LoadOrCreate()) Console.WriteLine(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
        return 0;

    case ["signer", var version, var installer, var output]:
        if (!File.Exists(keyFile)) return Fail("Aucune clé de signature sur ce PC.");
        using (var key = LoadOrCreate())
        using (var file = File.OpenRead(installer))
        {
            var release = new Release(version, Path.GetFileName(installer), file.Length, Convert.ToHexString(SHA256.HashData(file)));
            var text = release.Sign(key);
            Release.Verify(text, key.ExportSubjectPublicKeyInfo());
            File.WriteAllText(output, text);
        }
        return 0;

    case ["sauvegarder", var backup]:
        if (!File.Exists(keyFile)) return Fail("Aucune clé de signature sur ce PC.");
        if (File.Exists(backup)) return Fail("Ce fichier existe déjà.");
        var password = AskPassword("Mot de passe de la sauvegarde (12 caractères au moins) : ");
        if (password.Length < 12) return Fail("Mot de passe trop court.");
        if (password != AskPassword("Encore une fois : ")) return Fail("Les deux mots de passe sont différents.");
        using (var key = LoadOrCreate()) File.WriteAllText(backup, key.ExportEncryptedPkcs8PrivateKeyPem(password, protection));
        Console.WriteLine("Clé sauvegardée. Gardez ce fichier hors de ce PC, et le mot de passe ailleurs.");
        return 0;

    case ["restaurer", var backup]:
        if (File.Exists(keyFile)) return Fail("Une clé existe déjà sur ce PC : " + keyFile);
        using (var key = ECDsa.Create())
        {
            try { key.ImportFromEncryptedPem(File.ReadAllText(backup), AskPassword("Mot de passe de la sauvegarde : ")); }
            catch (CryptographicException) { return Fail("Mot de passe incorrect."); }
            Save(key);
        }
        Console.WriteLine("Clé restaurée.");
        return 0;

    default:
        return Fail("Usage : publique | signer <version> <installateur> <sortie> | sauvegarder <fichier> | restaurer <fichier>");
}

ECDsa LoadOrCreate()
{
    var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    if (File.Exists(keyFile)) key.ImportPkcs8PrivateKey(ProtectedData.Unprotect(File.ReadAllBytes(keyFile), null, DataProtectionScope.CurrentUser), out _);
    else Save(key);
    return key;
}

void Save(ECDsa key)
{
    Directory.CreateDirectory(Path.GetDirectoryName(keyFile)!);
    using var file = new FileStream(keyFile, FileMode.CreateNew); // Ne jamais écraser une clé.
    file.Write(ProtectedData.Protect(key.ExportPkcs8PrivateKey(), null, DataProtectionScope.CurrentUser));
}

static int Fail(string text)
{
    Console.Error.WriteLine(text);
    return 1;
}

static string AskPassword(string text)
{
    Console.Write(text);
    var typed = "";
    while (Console.ReadKey(intercept: true) is { Key: not ConsoleKey.Enter } k)
        typed = k.Key == ConsoleKey.Backspace ? typed[..Math.Max(0, typed.Length - 1)] : char.IsControl(k.KeyChar) ? typed : typed + k.KeyChar;
    Console.WriteLine();
    return typed;
}
