namespace CloudDisk.Core;

/// <summary>Journal des connexions et opérations sensibles. Ne contient ni code, ni contenu de fichier.</summary>
public sealed class Journal(string folder)
{
    const long MaxSize = 1024 * 1024;
    readonly Lock _lock = new();
    readonly string _file = Path.Combine(folder, "journal.log");

    public void Write(string what, string who = "", string detail = "")
    {
        var line = string.Join('\t', DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), what, who, detail).ReplaceLineEndings(" ");
        lock (_lock)
        {
            try
            {
                if (File.Exists(_file) && new FileInfo(_file).Length > MaxSize) File.Move(_file, _file + ".1", overwrite: true);
                File.AppendAllText(_file, line + Environment.NewLine);
            }
            catch (IOException) { /* Un journal indisponible ne doit pas couper le partage. */ }
        }
    }
}