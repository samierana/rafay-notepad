using System.Text;

namespace Services;

public class FileService
{
    public static async Task<string> ReadTextAsync(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new StreamReader(stream, Encoding.UTF8, true);
        return await reader.ReadToEndAsync();
    }

    public static async Task WriteTextAsync(string path, string text)
    {
        await File.WriteAllTextAsync(path, text, new UTF8Encoding(false));
    }
}