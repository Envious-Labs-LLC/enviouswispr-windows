using System.Text.Json;
using System.Text.Json.Nodes;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>What a copy installed from our website remembers about updates, apart from the Store's choice.</summary>
public sealed class WebsiteUpdateSettingsTests
{
    [Fact]
    public async Task AVersion49FileStartsWithQuietUpdatesOffWhateverTheStoreChoiceSays()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            await new JsonSettingsStore(path).SaveAsync(AppSettings.Default with { LaunchCount = 7 });
            var file = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            file["schemaVersion"] = 49;
            file.Remove("installWebsiteUpdatesAutomatically");
            file.Remove("notifiedUpdateVersion");
            file.Remove("givenUpUpdateVersion");
            Assert.True((bool)file["preferences"]!["installUpdatesAutomatically"]!);
            await File.WriteAllTextAsync(path, file.ToJsonString());

            var result = await new JsonSettingsStore(path).LoadAsync();

            Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
            Assert.Equal(49, result.SourceSchemaVersion);
            Assert.False(result.Settings.InstallWebsiteUpdatesAutomatically);
            Assert.Null(result.Settings.NotifiedUpdateVersion);
            Assert.Null(result.Settings.GivenUpUpdateVersion);
            Assert.True(result.Settings.Preferences.InstallUpdatesAutomatically);
        });
    }

    [Fact]
    public async Task TheChoiceAndTheVersionsAreSavedAndNeverLeaveInAProfile()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            await new JsonSettingsStore(path).SaveAsync(AppSettings.Default with
            {
                InstallWebsiteUpdatesAutomatically = true,
                NotifiedUpdateVersion = "7.8.9",
                GivenUpUpdateVersion = "4.5.6",
            });

            var loaded = (await new JsonSettingsStore(path).LoadAsync()).Settings;

            Assert.True(loaded.InstallWebsiteUpdatesAutomatically);
            Assert.Equal("7.8.9", loaded.NotifiedUpdateVersion);
            Assert.Equal("4.5.6", loaded.GivenUpUpdateVersion);

            var profile = JsonSerializer.Serialize(loaded.ToPortableProfile());
            Assert.DoesNotContain("WebsiteUpdates", profile, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("7.8.9", profile, StringComparison.Ordinal);
            Assert.DoesNotContain("4.5.6", profile, StringComparison.Ordinal);

            // Importing a profile keeps what this PC has.
            var imported = loaded.Apply(AppSettings.Default.ToPortableProfile());
            Assert.True(imported.InstallWebsiteUpdatesAutomatically);
            Assert.Equal("7.8.9", imported.NotifiedUpdateVersion);
            Assert.Equal("4.5.6", imported.GivenUpUpdateVersion);
        });
    }
}
