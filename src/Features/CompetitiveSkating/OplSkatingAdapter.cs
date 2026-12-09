using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace OPLServerBanners;

// All bindings belong to one enabled Workshop or local plugin instance.
internal sealed class OplSkatingAdapter
{
    internal Type PluginType { get; }
    private readonly PropertyInfo settings;
    private readonly FieldInfo physics;
    private readonly MethodInfo validate;
    private readonly FieldInfo originals;
    private readonly (FieldInfo Panel, FieldInfo Physics, FieldInfo? Body)[] fields;
    private static readonly Dictionary<string, string> TackleFields = new()
    {
        ["TackleSpeedThreshold"] = "tackleSpeedThreshold",
        ["TackleForceThreshold"] = "tackleForceThreshold",
        ["TackleBounceMax"] = "tackleBounceMaximumMagnitude",
        ["TackleForceMultiplier"] = "tackleForceMultiplier"
    };

    internal const string FileName = "OPLSkating.json";
    private readonly string configPath;
    internal CompetitiveSkatingSettingsData Defaults { get; }

    internal OplSkatingAdapter(Type plugin, string configPath)
    {
        PluginType = plugin;
        this.configPath = configPath;
        settings = plugin.GetProperty("Settings") ?? throw new MissingMemberException("Settings");
        physics = RequireField(settings.PropertyType, "Physics");
        validate = settings.PropertyType.GetMethod("Validate", Type.EmptyTypes) ?? throw new MissingMethodException("Validate");
        originals = RequireField(plugin.Assembly.GetType("OPLSkating.PhysicsOverrides", true), "Originals");
        fields = CompetitiveSkatingConfigRuntime.OplDefinitions.Select(d =>
        {
            var field = RequireField(physics.FieldType, d.Id);
            if (field.FieldType != typeof(float)) throw new InvalidDataException(d.Id);
            return (RequireField(typeof(CompetitiveSkatingSettingsData), d.Id), field,
                TackleFields.TryGetValue(d.Id, out var name) ? RequireField(typeof(PlayerBody), name) : null);
        }).ToArray();
        Defaults = Read(Activator.CreateInstance(settings.PropertyType));
    }

    private static FieldInfo RequireField(Type type, string name) =>
        AccessTools.Field(type, name) ?? throw new MissingFieldException(type.FullName, name);

    private object LiveConfig => settings.GetValue(null) ?? throw new InvalidOperationException("OPL Skating has no live settings.");
    internal CompetitiveSkatingSettingsData ReadLive() => Read(LiveConfig);

    private CompetitiveSkatingSettingsData Read(object config)
    {
        var result = new CompetitiveSkatingSettingsData();
        object source = physics.GetValue(config);
        foreach (var field in fields) field.Panel.SetValue(result, field.Physics.GetValue(source));
        return result;
    }

    private object Parse(JObject document)
    {
        var alias = document.Property("Settings", StringComparison.OrdinalIgnoreCase);
        if (alias != null)
        {
            if (document.Property("Physics", StringComparison.OrdinalIgnoreCase) != null)
                throw new InvalidDataException("Supply either Settings or Physics, not both.");
            alias.Replace(new JProperty("Physics", alias.Value));
        }
        object config = document.ToObject(settings.PropertyType, JsonSerializer.Create(new JsonSerializerSettings
        {
            MissingMemberHandling = MissingMemberHandling.Error
        })) ?? throw new InvalidDataException("Expected a skating configuration object.");
        validate.Invoke(config, null);
        return config;
    }

    private object ReadDocument(out string text, out JObject document)
    {
        text = File.ReadAllText(configPath);
        document = JObject.Parse(text, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        foreach (var section in document.DescendantsAndSelf().OfType<JObject>())
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (section.Properties().Any(p => !keys.Add(p.Name)))
                throw new InvalidDataException("Duplicate setting in " + section.Path + ".");
        }
        return Parse((JObject)document.DeepClone());
    }

    internal CompetitiveSkatingSettingsData ReadSaved() => Read(ReadDocument(out _, out _));

    private void WriteDraft(object config, CompetitiveSkatingSettingsData draft)
    {
        object target = physics.GetValue(config);
        foreach (var field in fields) field.Physics.SetValue(target, field.Panel.GetValue(draft));
        validate.Invoke(config, null);
    }

    internal bool Matches(CompetitiveSkatingSettingsData first, CompetitiveSkatingSettingsData second) =>
        fields.All(field => Equals(field.Panel.GetValue(first), field.Panel.GetValue(second)));

    internal void Save(CompetitiveSkatingSettingsData draft, CompetitiveSkatingSettingsData expected)
    {
        object config = ReadDocument(out string originalText, out var document);
        if (!Matches(Read(config), expected))
            throw new InvalidOperationException("Saved settings changed. Reopen F3 to refresh.");
        WriteDraft(config, draft);
        // Preserve unexposed physics entries, overrides and the spelling used by older documents.
        var section = document.Property("Physics", StringComparison.OrdinalIgnoreCase)
            ?? document.Property("Settings", StringComparison.OrdinalIgnoreCase);
        var values = section?.Value as JObject;
        if (values == null) document["Physics"] = values = new JObject();
        foreach (var field in fields)
        {
            float value = (float)field.Panel.GetValue(draft);
            if (value == (float)field.Panel.GetValue(expected)) continue;
            var existing = values.Property(field.Physics.Name, StringComparison.OrdinalIgnoreCase);
            values[existing?.Name ?? field.Physics.Name] = value;
        }
        string path = configPath;
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, document.ToString(Formatting.Indented) + Environment.NewLine);
            if (File.ReadAllText(path) != originalText)
                throw new IOException("The file changed during Save. Reopen F3 to refresh.");
            File.Replace(temp, path, null);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal void Submit(CompetitiveSkatingSettingsData draft)
    {
        object live = LiveConfig;
        object copy = Parse(JObject.FromObject(live));
        WriteDraft(copy, draft);
        object target = physics.GetValue(live);
        var changes = new List<(FieldInfo Field, object Target, float Before, float After)>();
        foreach (var field in fields)
        {
            float before = (float)field.Physics.GetValue(target);
            float after = (float)field.Panel.GetValue(draft);
            if (before == after) continue;
            changes.Add((field.Physics, target, before, after));
            if (field.Body == null) continue;

            // Only update skaters already initialised by the fork. It owns the originals for disable/restore.
            var initialised = (IDictionary)originals.GetValue(null);
            foreach (var player in PlayerRegistry.GetPlayers())
            {
                var body = player?.PlayerBody;
                if (!body || player!.IsReplay || player.Role == PlayerRole.Goalie || !initialised.Contains(body.GetEntityId())) continue;
                changes.Add((field.Body, body, (float)field.Body.GetValue(body), after));
            }
        }
        int applied = 0;
        try
        {
            for (; applied < changes.Count; applied++)
            {
                var change = changes[applied];
                change.Field.SetValue(change.Target, change.After);
            }
        }
        catch
        {
            while (applied > 0)
            {
                var change = changes[--applied];
                change.Field.SetValue(change.Target, change.Before);
            }
            throw;
        }
    }
}
