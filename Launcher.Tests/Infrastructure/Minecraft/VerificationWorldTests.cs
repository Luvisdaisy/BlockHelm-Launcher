/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 *
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Launcher.Application.Services;
using Launcher.Infrastructure.Minecraft;
using Launcher.Tests.Helpers;

namespace Launcher.Tests.Infrastructure.Minecraft;

public sealed class VerificationWorldTests : TestTempDirectory
{
    [Theory]
    [InlineData("1.20.1", 3465, false)]
    [InlineData("1.21.11", 4671, false)]
    [InlineData("26.4.1", 5141, true)]
    public void CreatesVersionedWorldAndRemovesOnlyOwnedDirectory(string version, int dataVersion, bool separate)
    {
        var saves = Path.Combine(TempRoot, "saves");
        var existing = Path.Combine(saves, "Existing");
        Directory.CreateDirectory(existing);
        var existingFile = Path.Combine(existing, "level.dat");
        File.WriteAllText(existingFile, "untouched");

        var world = VerificationWorld.Create(TempRoot, version);
        var path = Path.Combine(saves, world.Name);
        Assert.False(world.IsInUse);
        var level = ReadNbt(Path.Combine(path, "level.dat"));
        var data = Assert.IsType<Dictionary<string, object>>(level["Data"]);
        Assert.Equal(dataVersion, data["DataVersion"]);
        Assert.Equal(world.Name, data["LevelName"]);
        var versionTag = Assert.IsType<Dictionary<string, object>>(data["Version"]);
        Assert.Equal(dataVersion, versionTag["Id"]);

        Dictionary<string, object> generation;
        if (separate)
        {
            Assert.False(data.ContainsKey("WorldGenSettings"));
            var saved = ReadNbt(Path.Combine(path, "data", "minecraft", "world_gen_settings.dat"));
            Assert.Equal(dataVersion, saved["DataVersion"]);
            generation = Assert.IsType<Dictionary<string, object>>(saved["data"]);
        }
        else
        {
            generation = Assert.IsType<Dictionary<string, object>>(data["WorldGenSettings"]);
        }

        Assert.True(generation.ContainsKey(separate ? "generate_structures" : "generate_features"));
        var dimensions = Assert.IsType<Dictionary<string, object>>(generation["dimensions"]);
        Assert.Contains("minecraft:overworld", dimensions.Keys);
        Assert.Contains("minecraft:the_nether", dimensions.Keys);
        Assert.Contains("minecraft:the_end", dimensions.Keys);

        world.Dispose();
        world.Dispose();
        Assert.False(Directory.Exists(path));
        Assert.Equal("untouched", File.ReadAllText(existingFile));
    }

    [Fact]
    public void VerificationExcludesConcurrentLaunchAndExportUntilFinalCleanup()
    {
        var activity = new InstanceActivityCoordinator();
        using (activity.EnterLaunch(TempRoot))
            Assert.Throws<InstanceCleanupBusyException>(() => activity.EnterLaunch(TempRoot, verifyWorld: true));
        using (activity.EnterExport(TempRoot))
            Assert.Throws<InstanceCleanupBusyException>(() => activity.EnterLaunch(TempRoot, verifyWorld: true));

        var verification = activity.EnterLaunch(TempRoot, verifyWorld: true);
        using (activity.RetainLaunch(TempRoot))
        {
            verification.Dispose();
            Assert.Throws<InstanceCleanupBusyException>(() => activity.EnterLaunch(TempRoot));
            Assert.Throws<InstanceCleanupBusyException>(() => activity.EnterExport(TempRoot));
            Assert.Throws<InstanceCleanupBusyException>(() => activity.EnterRename(TempRoot));
            Assert.Throws<InstanceCleanupBusyException>(() => activity.EnterDelete(TempRoot));
        }
        using var normal = activity.EnterLaunch(TempRoot);
    }

    [Fact]
    public void InUseWorldIsNeverRemoved()
    {
        Directory.CreateDirectory(TempRoot);
        var world = VerificationWorld.Create(TempRoot, "1.21.11");
        var path = Path.Combine(TempRoot, "saves", world.Name);
        using var held = new FileStream(Path.Combine(path, "session.lock"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        held.Lock(0, 1);
        Assert.True(world.IsInUse);
        Assert.Throws<IOException>(() => world.Dispose());
        Assert.True(File.Exists(Path.Combine(path, "level.dat")));
    }

    [Fact]
    public void ChangedOwnershipPreventsDeletion()
    {
        Directory.CreateDirectory(TempRoot);
        var world = VerificationWorld.Create(TempRoot, "1.20.1");
        var path = Path.Combine(TempRoot, "saves", world.Name);
        File.WriteAllText(Path.Combine(path, ".blockhelm-verification"), "changed");

        Assert.Throws<InvalidDataException>(() => world.Dispose());
        Assert.True(File.Exists(Path.Combine(path, "level.dat")));
    }

    [Fact]
    public void UnknownVersionWithoutMetadataDoesNotCreateSaves()
    {
        Directory.CreateDirectory(TempRoot);
        Assert.Throws<NotSupportedException>(() => VerificationWorld.Create(TempRoot, "1.21.10"));
        Assert.False(Directory.Exists(Path.Combine(TempRoot, "saves")));
    }

    [Fact]
    public void ClientMetadataMustMatchBeforeCreatingWorld()
    {
        Directory.CreateDirectory(TempRoot);
        var jar = Path.Combine(TempRoot, "client.jar");
        using (var archive = ZipFile.Open(jar, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry("version.json").Open()))
            writer.Write("{\"id\":\"1.20.1\",\"world_version\":3465}");

        Assert.Throws<InvalidDataException>(() => VerificationWorld.Create(TempRoot, "1.21.11", jar));
        Assert.False(Directory.Exists(Path.Combine(TempRoot, "saves")));

        using var world = VerificationWorld.Create(TempRoot, "1.20.1", jar);
        Assert.True(File.Exists(Path.Combine(TempRoot, "saves", world.Name, "level.dat")));
    }

    [Fact]
    public void NewOptionsAreRemovedOnlyWhenUnchanged()
    {
        Directory.CreateDirectory(TempRoot);
        var options = Path.Combine(TempRoot, "options.txt");
        using (var world = VerificationWorld.Create(TempRoot, "26.4.1"))
        {
            Assert.Equal($"version:5141{Environment.NewLine}onboardAccessibility:false{Environment.NewLine}",
                File.ReadAllText(options));
        }
        Assert.False(File.Exists(options));

        using (var world = VerificationWorld.Create(TempRoot, "1.20.1"))
            File.AppendAllText(options, "lang:en_us\n");
        Assert.Contains("onboardAccessibility:true", File.ReadAllText(options));
        Assert.Contains("lang:en_us", File.ReadAllText(options));
    }

    [Theory]
    [InlineData("lang:en_us\r\nonboardAccessibility:true\r\n")]
    [InlineData("lang:en_us\r\n")]
    public void ExistingOptionsRestoreOnboardingWithoutLosingOtherChanges(string initial)
    {
        Directory.CreateDirectory(TempRoot);
        var options = Path.Combine(TempRoot, "options.txt");
        File.WriteAllText(options, initial);
        using (var world = VerificationWorld.Create(TempRoot, "1.20.1"))
        {
            Assert.Contains("onboardAccessibility:false", File.ReadAllText(options));
            File.AppendAllText(options, "fullscreen:true\r\n");
        }
        var restored = File.ReadAllText(options);
        Assert.Contains("onboardAccessibility:true", restored);
        Assert.Contains("lang:en_us", restored);
        Assert.Contains("fullscreen:true", restored);
    }

    [Fact]
    public void ExistingDisabledOnboardingIsNeverChanged()
    {
        Directory.CreateDirectory(TempRoot);
        var options = Path.Combine(TempRoot, "options.txt");
        const string initial = "lang:en_us\nonboardAccessibility:false\n";
        File.WriteAllText(options, initial);
        using (var world = VerificationWorld.Create(TempRoot, "1.20.1"))
            Assert.Equal(initial, File.ReadAllText(options));
        Assert.Equal(initial, File.ReadAllText(options));
    }

    [Fact]
    public void ExistingOptionsWithoutOnboardingAreRestoredExactlyWhenUnchanged()
    {
        Directory.CreateDirectory(TempRoot);
        var options = Path.Combine(TempRoot, "options.txt");
        const string initial = "lang:en_us\r\n";
        File.WriteAllText(options, initial);
        using (var world = VerificationWorld.Create(TempRoot, "1.20.1"))
            Assert.Contains("onboardAccessibility:false", File.ReadAllText(options));
        Assert.Equal(initial, File.ReadAllText(options));
    }

    [Fact]
    public void MalformedOnboardingDoesNotOverwriteOptionsOrLeaveAWorld()
    {
        Directory.CreateDirectory(TempRoot);
        var options = Path.Combine(TempRoot, "options.txt");
        const string initial = "onboardAccessibility:maybe\n";
        File.WriteAllText(options, initial);
        Assert.Throws<InvalidDataException>(() => VerificationWorld.Create(TempRoot, "1.20.1"));
        Assert.Equal(initial, File.ReadAllText(options));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(TempRoot, "saves")));
    }

    private static Dictionary<string, object> ReadNbt(string path)
    {
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        Assert.Equal(10, gzip.ReadByte());
        Assert.Equal("", ReadString(gzip));
        return ReadCompound(gzip);
    }

    private static Dictionary<string, object> ReadCompound(Stream stream)
    {
        var result = new Dictionary<string, object>();
        while (true)
        {
            var tag = stream.ReadByte();
            if (tag == 0)
                return result;
            if (tag < 0)
                throw new EndOfStreamException();

            var name = ReadString(stream);
            result.Add(name, tag switch
            {
                1 => ReadByte(stream),
                3 => ReadInt(stream),
                4 => ReadLong(stream),
                8 => ReadString(stream),
                9 => ReadList(stream),
                10 => ReadCompound(stream),
                _ => throw new InvalidDataException("Unexpected test NBT tag.")
            });
        }
    }

    private static object ReadList(Stream stream)
    {
        var type = ReadByte(stream);
        var count = ReadInt(stream);
        var values = new List<object>();
        for (var i = 0; i < count; i++)
            values.Add(type switch
            {
                3 => ReadInt(stream),
                8 => ReadString(stream),
                _ => throw new InvalidDataException("Unexpected test NBT list.")
            });
        return values;
    }

    private static int ReadByte(Stream stream) =>
        stream.ReadByte() is var value && value >= 0 ? value : throw new EndOfStreamException();

    private static int ReadInt(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[4];
        stream.ReadExactly(bytes);
        return BinaryPrimitives.ReadInt32BigEndian(bytes);
    }

    private static long ReadLong(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[8];
        stream.ReadExactly(bytes);
        return BinaryPrimitives.ReadInt64BigEndian(bytes);
    }

    private static string ReadString(Stream stream)
    {
        Span<byte> length = stackalloc byte[2];
        stream.ReadExactly(length);
        var bytes = new byte[BinaryPrimitives.ReadUInt16BigEndian(length)];
        stream.ReadExactly(bytes);
        return Encoding.UTF8.GetString(bytes);
    }
}
