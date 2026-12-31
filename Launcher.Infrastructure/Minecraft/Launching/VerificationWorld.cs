/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 *
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Launcher.Infrastructure.Minecraft;

/// <summary>A temporary, owned world for a single verification launch.</summary>
internal sealed partial class VerificationWorld : IDisposable
{
    private const string OwnerFile = ".blockhelm-verification";
    private readonly string worldDirectory;
    private readonly string ownerToken;
    private VerificationOptions? options;
    private bool disposed;

    private VerificationWorld(string instanceDirectory, string name, string ownerToken)
    {
        Name = name;
        worldDirectory = Path.Combine(instanceDirectory, "saves", name);
        this.ownerToken = ownerToken;
    }

    internal string Name { get; }

    // Minecraft holds a Java NIO file lock on session.lock while the world is open.
    internal bool IsInUse
    {
        get
        {
            if (disposed)
                return false;
            try
            {
                EnsureOwned();
                var lockPath = Path.Combine(worldDirectory, "session.lock");
                EnsureSafePath(lockPath);
                using var stream = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite,
                    FileShare.ReadWrite | FileShare.Delete);
                try
                {
                    stream.Lock(0, 1);
                    stream.Unlock(0, 1);
                    return false;
                }
                catch (IOException exception) when ((exception.HResult & 0xffff) == 33)
                {
                    return true;
                }
            }
            catch (InvalidDataException) { return false; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }

    internal static VerificationWorld Create(string instanceDirectory, string minecraftVersion) =>
        Create(instanceDirectory, minecraftVersion, null);

    internal static VerificationWorld Create(string instanceDirectory, string minecraftVersion, string? clientJarPath)
    {
        var version = ResolveVersion(minecraftVersion, clientJarPath);
        var root = Path.GetFullPath(instanceDirectory);
        EnsureSafePath(root);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException("Verification instance directory does not exist.");

        var saves = Path.Combine(root, "saves");
        EnsureSafePath(saves);
        Directory.CreateDirectory(saves);
        EnsureSafePath(saves);

        for (var attempt = 0; attempt < 8; attempt++)
        {
            var name = "BlockHelm-Verify-" + Guid.NewGuid().ToString("N");
            var world = new VerificationWorld(root, name, Guid.NewGuid().ToString("N"));
            // CreateDirectoryW reports an existing directory instead of opening it.
            if (!CreateDirectoryExclusive(world.worldDirectory))
                continue;

            try
            {
                EnsureSafePath(world.worldDirectory);
                using (var marker = new FileStream(Path.Combine(world.worldDirectory, OwnerFile),
                           FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var bytes = Encoding.ASCII.GetBytes(world.ownerToken);
                    marker.Write(bytes);
                }
                world.EnsureOwned();
                WriteCompressed(Path.Combine(world.worldDirectory, "level.dat"),
                    writer => WriteLevel(writer, name, version));

                if (version.SeparateWorldGen)
                {
                    var dataDirectory = Path.Combine(world.worldDirectory, "data", "minecraft");
                    EnsureSafePath(dataDirectory);
                    Directory.CreateDirectory(dataDirectory);
                    EnsureSafePath(dataDirectory);
                    WriteCompressed(Path.Combine(dataDirectory, "world_gen_settings.dat"), writer =>
                    {
                        writer.Compound("", () =>
                        {
                            writer.Int("DataVersion", version.DataVersion);
                            writer.Compound("data", () => WriteWorldGen(writer, true));
                        });
                    });
                }

                world.options = VerificationOptions.Prepare(root, version.DataVersion);
                return world;
            }
            catch
            {
                // Only remove the directory if its ownership marker was successfully written.
                // If ownership cannot be established, leave it in place.
                try { world.Dispose(); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                throw;
            }
        }

        throw new IOException("Could not allocate a verification world directory.");
    }

    public void Dispose()
    {
        if (disposed)
            return;

        try
        {
            EnsureSafePath(worldDirectory);
            if (Directory.Exists(worldDirectory))
            {
                EnsureOwned();
                if (IsInUse)
                    throw new IOException("The verification world is still open.");
                // Never recurse through links, including links created while the game was running.
                EnsureSafeTree(worldDirectory);
                Directory.Delete(worldDirectory, recursive: true);
            }
        }
        finally
        {
            options?.Restore();
            disposed = true;
        }
    }

    private void EnsureOwned()
    {
        EnsureSafePath(worldDirectory);
        var markerPath = Path.Combine(worldDirectory, OwnerFile);
        EnsureSafePath(markerPath);
        using var stream = new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != ownerToken.Length)
            throw new InvalidDataException("Verification world ownership could not be established.");
        using var reader = new StreamReader(stream, Encoding.ASCII, false);
        if (!string.Equals(reader.ReadToEnd(), ownerToken, StringComparison.Ordinal))
            throw new InvalidDataException("Verification world ownership could not be established.");
    }

    private static void EnsureSafePath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath) ?? throw new InvalidDataException("Invalid verification path.");
        var current = root;
        Inspect(current);
        foreach (var part in Path.GetRelativePath(root, fullPath).Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
                continue;
            current = Path.Combine(current, part);
            Inspect(current);
        }

        static void Inspect(string current)
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Verification paths cannot contain reparse points.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static void EnsureSafeTree(string directory)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            EnsureSafePath(entry);
            if ((File.GetAttributes(entry) & FileAttributes.Directory) != 0)
                EnsureSafeTree(entry);
        }
    }

    private static bool CreateDirectoryExclusive(string path)
    {
        if (CreateDirectoryW(path, IntPtr.Zero))
            return true;

        var error = Marshal.GetLastWin32Error();
        if (error is 80 or 183)
            return false;
        throw new IOException("Could not create verification world directory.", new Win32Exception(error));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);

    private sealed record WorldVersion(string Name, int DataVersion, bool SeparateWorldGen);

    private static WorldVersion ResolveVersion(string minecraftVersion, string? clientJarPath)
    {
        // Only stable releases have a known world-layout boundary here.
        var match = Regex.Match(minecraftVersion, @"^(?<major>\d{1,2})\.(?<minor>\d{1,2})(?:\.\d{1,3})?$",
            RegexOptions.CultureInvariant);
        if (!match.Success
            || !int.TryParse(match.Groups["major"].Value, out var major)
            || !int.TryParse(match.Groups["minor"].Value, out var minor)
            || !(major == 1 && minor is >= 20 and <= 21 || major is >= 26 and <= 99))
            throw new NotSupportedException("This Minecraft version is not supported for verification worlds.");

        int dataVersion;
        if (clientJarPath is not null)
        {
            using var jar = ZipFile.OpenRead(clientJarPath);
            var entry = jar.GetEntry("version.json")
                ?? throw new InvalidDataException("The Minecraft client has no version metadata.");
            if (entry.Length > 64 * 1024)
                throw new InvalidDataException("The Minecraft client version metadata is too large.");
            using var stream = entry.Open();
            using var json = JsonDocument.Parse(stream);
            var metadata = json.RootElement;
            if (!metadata.TryGetProperty("id", out var id)
                || !string.Equals(id.GetString(), minecraftVersion, StringComparison.Ordinal)
                || !metadata.TryGetProperty("world_version", out var number)
                || !number.TryGetInt32(out dataVersion) || dataVersion <= 0)
                throw new InvalidDataException("The Minecraft client version metadata does not match.");
        }
        else
        {
            dataVersion = minecraftVersion switch
            {
                "1.20.1" => 3465,
                "1.21.11" => 4671,
                "26.4.1" => 5141,
                _ => throw new NotSupportedException("Minecraft client version metadata is required.")
            };
        }

        return new WorldVersion(minecraftVersion, dataVersion, major >= 26);
    }

    private static void WriteLevel(NbtWriter writer, string name, WorldVersion version)
    {
        writer.Compound("", () => writer.Compound("Data", () =>
        {
            writer.Int("DataVersion", version.DataVersion);
            writer.Int("version", 19133);
            writer.String("LevelName", name);
            writer.Int("GameType", 1);
            writer.Byte("allowCommands", 1);
            writer.Byte("initialized", 0);
            writer.Long("LastPlayed", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            writer.Long("Time", 0);
            if (version.SeparateWorldGen)
            {
                writer.Compound("difficulty_settings", () =>
                {
                    writer.String("difficulty", "peaceful");
                    writer.Byte("hardcore", 0);
                    writer.Byte("locked", 0);
                });
                if (version.DataVersion >= 5023)
                    writer.IntList("version_history", [version.DataVersion]);
            }
            else
            {
                writer.Byte("hardcore", 0);
                writer.Byte("Difficulty", 0);
                writer.Byte("DifficultyLocked", 0);
                writer.Long("DayTime", 1000);
                WriteWorldGenNamed(writer);
            }

            writer.Compound("Version", () =>
            {
                writer.Int("Id", version.DataVersion);
                writer.String("Name", version.Name);
                writer.String("Series", "main");
                writer.Byte("Snapshot", 0);
            });
            writer.Compound("DataPacks", () =>
            {
                writer.StringList("Enabled", ["vanilla"]);
                writer.StringList("Disabled", []);
            });
        }));
    }

    private static void WriteWorldGenNamed(NbtWriter writer) =>
        writer.Compound("WorldGenSettings", () => WriteWorldGen(writer, false));

    private static void WriteWorldGen(NbtWriter writer, bool separate)
    {
        writer.Long("seed", 0);
        writer.Byte(separate ? "generate_structures" : "generate_features", 0);
        writer.Byte("bonus_chest", 0);
        writer.Compound("dimensions", () =>
        {
            Dimension("minecraft:overworld", "minecraft:overworld", "minecraft:overworld", "minecraft:overworld");
            Dimension("minecraft:the_nether", "minecraft:the_nether", "minecraft:nether", "minecraft:nether");
            Dimension("minecraft:the_end", "minecraft:the_end", "minecraft:end", null);
        });

        void Dimension(string name, string type, string settings, string? preset)
        {
            writer.Compound(name, () =>
            {
                writer.String("type", type);
                writer.Compound("generator", () =>
                {
                    writer.String("type", "minecraft:noise");
                    writer.String("settings", settings);
                    writer.Compound("biome_source", () =>
                    {
                        writer.String("type", preset is null ? "minecraft:the_end" : "minecraft:multi_noise");
                        if (preset is not null)
                            writer.String("preset", preset);
                    });
                });
            });
        }
    }

    private static void WriteCompressed(string path, Action<NbtWriter> write)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var gzip = new GZipStream(file, CompressionLevel.Optimal);
        write(new NbtWriter(gzip));
    }

    // NBT uses big-endian numeric values. All strings here are ASCII protocol identifiers.
    private sealed class NbtWriter(Stream stream)
    {
        public void Compound(string name, Action content)
        {
            Header(10, name);
            content();
            stream.WriteByte(0);
        }

        public void Byte(string name, byte value)
        {
            Header(1, name);
            stream.WriteByte(value);
        }

        public void Int(string name, int value)
        {
            Header(3, name);
            WriteInt(value);
        }

        public void Long(string name, long value)
        {
            Header(4, name);
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(bytes, value);
            stream.Write(bytes);
        }

        public void String(string name, string value)
        {
            Header(8, name);
            WriteString(value);
        }

        public void StringList(string name, string[] values)
        {
            Header(9, name);
            stream.WriteByte(8);
            WriteInt(values.Length);
            foreach (var value in values)
                WriteString(value);
        }

        public void IntList(string name, int[] values)
        {
            Header(9, name);
            stream.WriteByte(3);
            WriteInt(values.Length);
            foreach (var value in values)
                WriteInt(value);
        }

        private void Header(byte type, string name)
        {
            stream.WriteByte(type);
            WriteString(name);
        }

        private void WriteString(string value)
        {
            var bytes = Encoding.ASCII.GetBytes(value);
            Span<byte> length = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)bytes.Length));
            stream.Write(length);
            stream.Write(bytes);
        }

        private void WriteInt(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            stream.Write(bytes);
        }
    }
}
