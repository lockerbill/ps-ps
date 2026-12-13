using FluentAssertions;
using Psps.Cli;
using Psps.Core.Ids;

namespace Psps.Server.Tests.Cli;

public sealed class ProfilesTests
{
    private static string TempPath() =>
        Path.Combine(Path.GetTempPath(), "psps-tests", "profiles-" + Ulid.NewString() + ".toml");

    [Fact]
    public void Round_trips_server_and_key_through_a_temp_file()
    {
        var path = TempPath();
        try
        {
            var file = new ProfilesFile { Current = "laptop" };
            file.Profiles["laptop"] = new ProfileEntry { Server = "http://localhost:8080", Key = "psps_abc123_secret" };
            file.Profiles["work"] = new ProfileEntry { Server = "https://ps.example.com" };

            Profiles.Save(path, file);
            var loaded = Profiles.Load(path);

            loaded.Current.Should().Be("laptop");
            loaded.Profiles.Should().ContainKey("laptop");
            loaded.Profiles["laptop"].Server.Should().Be("http://localhost:8080");
            loaded.Profiles["laptop"].Key.Should().Be("psps_abc123_secret");
            loaded.Profiles["work"].Server.Should().Be("https://ps.example.com");
            loaded.Profiles["work"].Key.Should().BeNull();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Use_switches_the_current_profile()
    {
        var path = TempPath();
        try
        {
            var file = new ProfilesFile { Current = "a" };
            file.Profiles["a"] = new ProfileEntry { Server = "http://a" };
            file.Profiles["b"] = new ProfileEntry { Server = "http://b" };
            Profiles.Save(path, file);

            var reloaded = Profiles.Load(path);
            reloaded.Current = "b";
            Profiles.Save(path, reloaded);

            Profiles.Load(path).Current.Should().Be("b");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Escapes_quotes_and_backslashes_in_values()
    {
        var path = TempPath();
        try
        {
            var file = new ProfilesFile();
            file.Profiles["odd"] = new ProfileEntry { Server = "http://host/\"weird\"\\path" };
            Profiles.Save(path, file);

            var loaded = Profiles.Load(path);
            loaded.Profiles["odd"].Server.Should().Be("http://host/\"weird\"\\path");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Load_of_a_missing_file_returns_an_empty_model()
    {
        var path = TempPath();
        var loaded = Profiles.Load(path);
        loaded.Current.Should().BeNull();
        loaded.Profiles.Should().BeEmpty();
    }

    [Fact]
    public void DefaultPath_ends_with_profiles_toml_under_a_psps_directory()
    {
        var path = Profiles.DefaultPath();
        path.Should().EndWith(Path.Combine("psps", "profiles.toml"));
    }

    [Fact]
    public void Save_sets_owner_only_permissions_on_unix()
    {
        // File.SetUnixFileMode throws PlatformNotSupportedException on Windows, and permission bits are not a
        // Windows concept in the first place — nothing to assert there.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var path = TempPath();
        try
        {
            var file = new ProfilesFile { Current = "laptop" };
            file.Profiles["laptop"] = new ProfileEntry { Server = "http://localhost:8080", Key = "psps_abc123_secret" };
            Profiles.Save(path, file);

            var mode = File.GetUnixFileMode(path);
            mode.Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Save_leaves_no_temp_file_behind()
    {
        var path = TempPath();
        try
        {
            var file = new ProfilesFile { Current = "laptop" };
            file.Profiles["laptop"] = new ProfileEntry { Server = "http://localhost:8080" };
            Profiles.Save(path, file);

            var dir = Path.GetDirectoryName(path)!;
            Directory.EnumerateFiles(dir, Path.GetFileName(path) + ".tmp-*").Should().BeEmpty();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Save_quotes_a_profile_name_containing_special_characters_and_round_trips_it()
    {
        var path = TempPath();
        try
        {
            var file = new ProfilesFile { Current = "my.laptop 2" };
            file.Profiles["my.laptop 2"] = new ProfileEntry { Server = "http://host" };
            Profiles.Save(path, file);

            var text = File.ReadAllText(path);
            text.Should().Contain("[profiles.\"my.laptop 2\"]");

            var loaded = Profiles.Load(path);
            loaded.Current.Should().Be("my.laptop 2");
            loaded.Profiles["my.laptop 2"].Server.Should().Be("http://host");
        }
        finally
        {
            File.Delete(path);
        }
    }
}
