using System.Text.Json;

namespace BattCtl.App.Services;

// The start type the user last asked for on a service, with the time it was
// set. Kept on disk so a later refresh can tell "the app that owns this service
// changed it back" from "BattCtl lost the setting".
public sealed record ServiceIntent(string Target, DateTimeOffset ChangedAt);

public sealed class ServiceIntentStore
{
    private readonly string _path;
    private Dictionary<string, ServiceIntent> _intents = new(StringComparer.OrdinalIgnoreCase);

    public ServiceIntentStore()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BattCtl.App",
            "service-intents.json"))
    {
    }

    public ServiceIntentStore(string path)
    {
        _path = path;
        Load();
    }

    public IReadOnlyDictionary<string, ServiceIntent> Intents => _intents;

    public void Record(string serviceName, ServiceStartType target)
    {
        if (string.IsNullOrEmpty(serviceName))
        {
            return;
        }

        _intents[serviceName] = new ServiceIntent(target.ToString(), DateTimeOffset.Now);
        Save();
    }

    public void Forget(string serviceName)
    {
        if (_intents.Remove(serviceName))
        {
            Save();
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return;
            }

            var data = JsonSerializer.Deserialize<Dictionary<string, ServiceIntent>>(File.ReadAllText(_path));
            if (data is not null)
            {
                _intents = new Dictionary<string, ServiceIntent>(data, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException
            or UnauthorizedAccessException or NotSupportedException)
        {
            // A damaged or unreadable store must never break the page.
        }
    }

    private void Save()
    {
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(_path, JsonSerializer.Serialize(_intents, new JsonSerializerOptions
            {
                WriteIndented = true,
            }));
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException or NotSupportedException)
        {
        }
    }
}
