/*
 * BlockHelm Launcher
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.IO.Compression;
using System.Text;
using Launcher.Infrastructure.Ai;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed class FabricLoaderRequirementsTests
{
    [Theory]
    [InlineData("\">=0.16.10\"", "0.16.10")]
    [InlineData("\">= 0.16.10\"", "0.16.10")]
    [InlineData("\"=0.16.10\"", "0.16.10")]
    [InlineData("[\">=0.17.0\",\">=0.16.10\"]", "0.16.10")]
    [InlineData("[\">=0.17.0\",\"*\"]", null)]
    [InlineData("[\">=0.17.0\",null]", null)]
    [InlineData("\">0.16.10\"", null)]
    [InlineData("\"~0.16.10\"", null)]
    [InlineData("\">=0.16.10 <0.17.0\"", null)]
    [InlineData("\">=invalid\"", null)]
    public void ReadsOnlyCertainLowerBounds(string predicate, string? expected)
    {
        using var jar = CreateJar("{\"depends\":{\"fabricloader\":" + predicate + "}}");

        Assert.Equal(expected, FabricLoaderRequirements.ReadMinimum(jar));
    }

    [Fact]
    public void UsesHighestBoundFromDeclaredNestedJarsAndPreservesStream()
    {
        using var nested = CreateJar("""{"depends":{"fabricloader":">=0.16.10"}}""");
        using var ignored = CreateJar("""{"depends":{"fabricloader":">=0.99.0"}}""");
        using var jar = CreateJar(
            """{"depends":{"fabricloader":">=0.9.0"},"jars":[{"file":"META-INF/jars/child.jar"}]}""",
            ("META-INF/jars/child.jar", nested.ToArray()),
            ("ignored.jar", ignored.ToArray()));
        jar.Position = 7;

        Assert.Equal("0.16.10", FabricLoaderRequirements.ReadMinimum(jar));
        Assert.True(jar.CanRead);
        Assert.Equal(7, jar.Position);
    }

    [Fact]
    public void IgnoresOversizedMetadataAndUnreadableArchives()
    {
        using var oversized = CreateJar(
            "{\"depends\":{\"fabricloader\":\">=0.99.0\"},\"padding\":\"" + new string('x', 70_000) + "\"}");
        using var invalid = new MemoryStream(Encoding.UTF8.GetBytes("not a zip"));
        Assert.Null(FabricLoaderRequirements.ReadMinimum(oversized));
        Assert.Null(FabricLoaderRequirements.ReadMinimum(invalid));
    }

    [Fact]
    public void RejectsUnsafeNestedPathsAndContinuesPastInvalidNestedJars()
    {
        using var nested = CreateJar("""{"depends":{"fabricloader":">=0.99.0"}}""");
        using var jar = CreateJar(
            """{"depends":{"fabricloader":">=0.16.0"},"jars":[{"file":"../bad.jar"},{"file":"broken.jar"}]}""",
            ("../bad.jar", nested.ToArray()),
            ("broken.jar", [1, 2, 3]));

        Assert.Equal("0.16.0", FabricLoaderRequirements.ReadMinimum(jar));
    }

    private static MemoryStream CreateJar(string metadata, params (string Name, byte[] Bytes)[] entries)
    {
        var result = new MemoryStream();
        using (var archive = new ZipArchive(result, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var stream = archive.CreateEntry("fabric.mod.json").Open())
                stream.Write(Encoding.UTF8.GetBytes(metadata));
            foreach (var (name, bytes) in entries)
            {
                using var stream = archive.CreateEntry(name).Open();
                stream.Write(bytes);
            }
        }
        result.Position = 0;
        return result;
    }
}
