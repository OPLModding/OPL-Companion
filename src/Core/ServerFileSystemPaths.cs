using System;
using System.IO;
using System.Reflection;

namespace OPLServerBanners;

internal static class ServerFileSystemPaths
{
    private const string ServerConfigFileName = "server_config.json";
    private const string ConfigDirectoryName = "config";

    public static string GetGameRootPath()
    {
        string dataPath = UnityEngine.Application.dataPath;
        if (!string.IsNullOrEmpty(dataPath) && Directory.GetParent(dataPath) is DirectoryInfo gameRoot)
            return gameRoot.FullName;

        string baseDirectory = GetFullPath(AppDomain.CurrentDomain.BaseDirectory);
        if (LooksLikeGameRoot(baseDirectory))
        {
            return baseDirectory;
        }

        DirectoryInfo? current = new DirectoryInfo(GetPluginDirectoryPath());
        while (current != null)
        {
            if (LooksLikeGameRoot(current.FullName))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return baseDirectory;
    }

    public static string GetConfigDirectoryPath()
    {
        return Path.Combine(GetGameRootPath(), ConfigDirectoryName);
    }

    public static string GetPluginDirectoryPath()
    {
        string assemblyDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)
                                   ?? AppDomain.CurrentDomain.BaseDirectory;
        return GetFullPath(assemblyDirectory);
    }

    // Resolve old flat installs before the defaults bundled with the current build.
    public static string GetLegacyContentPath(string name)
    {
        string content = GetPluginDirectoryPath();
        var current = new DirectoryInfo(content);
        if (current.Name.StartsWith("B", StringComparison.Ordinal) &&
            ushort.TryParse(current.Name.Substring(1), out _) && current.Parent != null)
        {
            string legacy = Path.Combine(current.Parent.FullName, name);
            if (File.Exists(legacy) || Directory.Exists(legacy))
                return legacy;
        }
        if (!Plugin.IsDedicatedServer())
        {
            var workshop = ModManager.GetModById(ClientRequirement.WorkshopId);
            if (!string.IsNullOrEmpty(workshop?.Path))
            {
                string legacy = Path.Combine(workshop.Path, name);
                if (File.Exists(legacy) || Directory.Exists(legacy))
                    return legacy;
            }
        }
        return Path.Combine(content, name);
    }

    public static string GetWritableConfigPath(string name)
    {
        string directory = Path.Combine(GetConfigDirectoryPath(), Plugin.ModName);
        Directory.CreateDirectory(directory);
        string destination = Path.Combine(directory, name);
        if (File.Exists(destination))
            return destination;

        string source = GetLegacyContentPath(name);
        if (File.Exists(source))
        {
            string temporary = Path.Combine(directory, Path.GetRandomFileName());
            try
            {
                File.Copy(source, temporary);
                try { File.Move(temporary, destination); }
                catch (IOException) when (File.Exists(destination)) { }
            }
            finally { File.Delete(temporary); }
        }
        return destination;
    }

    private static bool LooksLikeGameRoot(string path)
    {
        return File.Exists(Path.Combine(path, ServerConfigFileName))
               || Directory.Exists(Path.Combine(path, ConfigDirectoryName))
               || File.Exists(Path.Combine(path, "Puck.exe"));
    }

    private static string GetFullPath(string path)
    {
        return Path.GetFullPath(string.IsNullOrWhiteSpace(path)
            ? AppDomain.CurrentDomain.BaseDirectory
            : path);
    }
}
