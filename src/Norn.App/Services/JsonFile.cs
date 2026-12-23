using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;

namespace Norn.App.Services;

/// <summary>Norn's small JSON files, in <see cref="AppPaths.DataFolder"/>. Trouble with one never stops the app.</summary>
internal static class JsonFile
{
    /// <summary>What the file holds, or a new <typeparamref name="T"/> if there's no file, or it can't be read.</summary>
    /// <returns>The value; and why the file couldn't be read, for the log (null if it could, or there's none).</returns>
    public static (T Value, string? Problem) Load<T>(string name, JsonTypeInfo<T> type) where T : class, new()
    {
        try
        {
            string path = PathOf(name);
            return (File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), type) ?? new T() : new T(), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return (new T(), ex.Message);
        }
    }

    /// <summary>Writes the file through a temporary one, so a crash never leaves half a file. A failure is only logged.</summary>
    public static void Save(string name, string json, ILogger log)
    {
        try
        {
            string path = PathOf(name);
            string temp = path + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.FileNotSaved(name, ex.Message);
        }
    }

    private static string PathOf(string name) => Path.Combine(AppPaths.DataFolder, name);
}
