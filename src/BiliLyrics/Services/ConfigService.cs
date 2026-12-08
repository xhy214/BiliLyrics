using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using BiliLyrics.Models;

namespace BiliLyrics.Services;

public sealed class ConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly object _saveLock = new();

    public ConfigService()
    {
        DirectoryPath = AppPaths.DataDirectory;
        FilePath = AppPaths.ConfigPath;
        Config = Load();
    }

    public string DirectoryPath { get; }

    public string FilePath { get; }

    public AppConfig Config { get; }

    public void Save()
    {
        lock (_saveLock)
        {
            try
            {
                Directory.CreateDirectory(DirectoryPath);
                var tempPath = FilePath + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(Config, JsonOptions));
                File.Move(tempPath, FilePath, overwrite: true);
            }
            catch
            {
                // 配置写入失败不影响当前会话
            }
        }
    }

    private AppConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var config = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath), JsonOptions);
                if (config is not null)
                {
                    return config;
                }
            }
        }
        catch
        {
            // 配置损坏时回退到默认配置
        }

        return new AppConfig { AutoStart = !IsDevelopmentBuild() };
    }

    private static bool IsDevelopmentBuild()
    {
        var baseDirectory = AppContext.BaseDirectory;
        return baseDirectory.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase)
            || baseDirectory.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase);
    }
}
