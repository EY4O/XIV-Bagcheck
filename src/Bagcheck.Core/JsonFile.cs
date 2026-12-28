using System.Text.Json;

namespace Bagcheck.Core;

/// <summary>
/// Reads and writes one of Bagcheck's own JSON files. A damaged file is set aside and a new one started; a file that
/// can't be read for any other reason is left alone and not written this session.
/// </summary>
internal sealed class JsonFile<T>(string path, string what) where T : class
{
    private bool canWrite = true;

    /// <summary>Something the player should know, from loading or from the last save.</summary>
    public string? Problem => saveProblem ?? loadProblem;

    private string? loadProblem;
    private string? saveProblem;

    /// <summary>The saved document, or null if there is none to use.</summary>
    public T? Load(Func<T, bool> valid)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var document = JsonSerializer.Deserialize<T>(File.ReadAllText(path));
            if (document == null || !valid(document)) throw new JsonException("The contents aren't what Bagcheck saves.");
            return document;
        }
        catch (JsonException)
        {
            SetAside();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            canWrite = false;
            loadProblem = $"Your saved {what} couldn't be read, so changes won't be saved this session: {ex.Message}";
        }
        return null;
    }

    /// <summary>Whether the document is safely on disk, or can't be and shouldn't be tried again.</summary>
    public bool Save(T document)
    {
        if (!canWrite) return true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            // Written in full beside the old file first, so a crash part way never leaves half a file.
            using (var stream = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, document);
                stream.Flush(true);
            }
            File.Move(path + ".tmp", path, true);
            saveProblem = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            saveProblem = $"Couldn't save your {what}: {ex.Message}";
            return false;
        }
    }

    private void SetAside()
    {
        var copy = path + ".damaged";
        try
        {
            File.Move(path, copy, true);
            loadProblem = $"Your saved {what} were damaged, so Bagcheck started again. The old file is kept as {Path.GetFileName(copy)}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            canWrite = false;
            loadProblem = $"Your saved {what} are damaged and couldn't be set aside, so changes won't be saved this session: {ex.Message}";
        }
    }
}
