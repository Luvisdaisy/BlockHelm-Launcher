/*
 * BlockHelm Launcher
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Launcher.Infrastructure.Modrinth;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed class ModrinthFabricRequirementsTests : TestTempDirectory
{
    [Fact]
    public async Task ValidatesAndCachesVerifiedApiJar()
    {
        using var handler = new ApiHandler();
        using var client = new HttpClient(handler);
        var service = new ModrinthService(client);

        Assert.Equal("0.16.10", await service.GetApiMinimumAsync("1.20.1", "abc123", default));
        Assert.Equal("0.16.10", await service.GetApiMinimumAsync("1.20.1", "abc123", default));
        Assert.Equal(2, handler.Requests);
    }

    [Theory]
    [InlineData("project")]
    [InlineData("game")]
    [InlineData("loader")]
    [InlineData("host")]
    [InlineData("hash")]
    [InlineData("size")]
    public async Task RejectsUntrustedOrIncompatibleApiFiles(string fault)
    {
        using var handler = new ApiHandler(fault);
        using var client = new HttpClient(handler);
        var service = new ModrinthService(client);

        Assert.Null(await service.GetApiMinimumAsync("1.20.1", "abc123", default));
        Assert.Null(await service.GetApiMinimumAsync("1.20.1", "abc123", default));
        Assert.Equal(fault == "hash" ? 4 : 2, handler.Requests);
    }

    [Fact]
    public void InstalledReadRejectsFilesOutsideInstanceMods()
    {
        var mods = Directory.CreateDirectory(Path.Combine(TempRoot, "instance", "mods")).FullName;
        var path = Path.Combine(mods, "example.jar");
        File.WriteAllBytes(path, CreateJar());
        using var client = new HttpClient(new ApiHandler());
        var service = new ModrinthService(client);
        var instance = new GameInstance { InstanceDirectory = Path.GetDirectoryName(mods)! };
        var mod = new LocalMod { FileName = "example.jar", FullPath = path };

        Assert.Equal("0.16.10", service.ReadInstalledMinimum(instance, mod));
        mod.FullPath = Path.Combine(TempRoot, "outside.jar");
        File.WriteAllBytes(mod.FullPath, CreateJar());
        Assert.Null(service.ReadInstalledMinimum(instance, mod));
        mod.FileName = "../outside.jar";
        Assert.Null(service.ReadInstalledMinimum(instance, mod));
    }

    private static byte[] CreateJar()
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = archive.CreateEntry("fabric.mod.json").Open();
            entry.Write(Encoding.UTF8.GetBytes("""{"depends":{"fabricloader":">=0.16.10"}}"""));
        }
        return output.ToArray();
    }

    private sealed class ApiHandler(string? fault = null) : HttpMessageHandler
    {
        private readonly byte[] jar = CreateJar();
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            if (request.RequestUri!.Host == "cdn.modrinth.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jar) });

            Assert.Equal("https://api.modrinth.com/v2/version/abc123", request.RequestUri.AbsoluteUri);
            var metadata = JsonSerializer.Serialize(new
            {
                id = "abc123",
                project_id = fault == "project" ? "other" : "P7dR8mSH",
                game_versions = new[] { fault == "game" ? "1.19.4" : "1.20.1" },
                loaders = new[] { fault == "loader" ? "quilt" : "fabric" },
                files = new[]
                {
                    new
                    {
                        filename = "api.jar",
                        url = fault == "host" ? "https://cdn.modrinth.com.evil.test/api.jar" : "https://cdn.modrinth.com/api.jar",
                        primary = true,
                        size = fault == "size" ? 9 * 1024 * 1024 : jar.Length,
                        hashes = new { sha512 = fault == "hash" ? new string('0', 128) : Convert.ToHexString(SHA512.HashData(jar)) }
                    }
                }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(metadata) });
        }
    }
}
