namespace DeskBuddy;

/// Jurnal de depanare pentru legătura cu placa (link.log lângă settings.json): pauze în trimitere, pași lenți,
/// portul USB închis și de ce. Doar evenimente rare, deci fișierul rămâne mic (maxim ~256 KB, apoi link.log.old).
static class Diag
{
    static readonly object gate = new();
    static string FilePath => Path.Combine(AppSettings.Dir, "link.log");

    public static void Log(string msg)
    {
        try
        {
            lock (gate)
            {
                Directory.CreateDirectory(AppSettings.Dir);
                var f = new FileInfo(FilePath);
                if (f.Exists && f.Length > 256 * 1024) File.Move(FilePath, FilePath + ".old", true);
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}{Environment.NewLine}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
