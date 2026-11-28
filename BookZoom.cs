using System.Security.Cryptography;
using System.Text;

namespace Reader;

internal static class BookZoom
{
    public static string SettingsFile(string pdfPath)
    {
        string path = Path.GetFullPath(pdfPath);
        if (OperatingSystem.IsWindows()) path = path.ToUpperInvariant();
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Reader", "zoom", id + ".txt");
    }

    public static int? Read(string file)
    {
        try
        {
            if (File.Exists(file) && int.TryParse(File.ReadAllText(file), out int percent)) return percent;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException) { }
        return null;
    }

    public static void Write(string file, int percent)
    {
        string temp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            try
            {
                File.WriteAllText(temp, percent.ToString());
                File.Move(temp, file, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException) { }
    }
}
