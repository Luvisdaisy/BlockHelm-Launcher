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
using Launcher.Infrastructure.Ai;
using Launcher.Infrastructure.Modrinth;

namespace Launcher.Tests.Infrastructure.Ai;

public sealed class ModrinthModRequirementsTests
{
    [Theory]
    [InlineData("""{"depends":{"fabricloader":">=0.19.4"}}""", "0.19.4")]
    [InlineData("""{"depends":{"minecraft":"1.20.1"}}""", "")]
    [InlineData("""{"depends":{"fabricloader":"~0.19.4"}}""", null)]
    [InlineData("""{"jars":[{"file":"missing.jar"}]}""", null)]
    public void DistinguishesMissingBoundsFromUnreadableRequirements(string metadata, string? expected)
    {
        using var jar = CreateJar(metadata);
        jar.Position = 3;
        Assert.Equal(expected, FabricLoaderRequirements.ReadRequirement(jar));
        Assert.Equal(3, jar.Position);
    }

    [Fact]
    public async Task VerifiesAndCachesModJar()
    {
        using var handler = new ModHandler();
        using var client = new HttpClient(handler);
        var service = new ModrinthService(client);
        Assert.Equal("0.19.4", await service.GetModMinimumAsync("1.20.1", "jei", "XgC44Ayp", default));
        Assert.Equal("0.19.4", await service.GetModMinimumAsync("1.20.1", "jei", "XgC44Ayp", default));
        Assert.Equal(2, handler.Requests);
    }

    [Theory]
    [InlineData("project")]
    [InlineData("version")]
    [InlineData("game")]
    [InlineData("loader")]
    [InlineData("host")]
    [InlineData("size")]
    [InlineData("hash")]
    public async Task RejectsUntrustedMetadataOrFiles(string fault)
    {
        using var handler = new ModHandler(fault);
        using var client = new HttpClient(handler);
        var service = new ModrinthService(client);
        Assert.Null(await service.GetModMinimumAsync("1.20.1", "jei", "XgC44Ayp", default));
        Assert.Equal(fault == "hash" ? 2 : 1, handler.Requests);
    }

    [Fact]
    public async Task CallerCancellationPropagates()
    {
        using var handler = new ModHandler();
        using var client = new HttpClient(handler);
        var service = new ModrinthService(client);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.GetModMinimumAsync("1.20.1", "jei", "XgC44Ayp", cancellation.Token));
        Assert.Equal(0, handler.Requests);
    }

    private static MemoryStream CreateJar(string metadata)
    {
        var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = archive.CreateEntry("fabric.mod.json").Open();
            entry.Write(Encoding.UTF8.GetBytes(metadata));
        }
        output.Position = 0;
        return output;
    }

    private sealed class ModHandler(string? fault = null) : HttpMessageHandler
    {
        private readonly byte[] jar = CreateJar("""{"depends":{"fabricloader":">=0.19.4"}}""").ToArray();
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            if (request.RequestUri!.Host == "cdn.modrinth.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jar) });
            Assert.Equal("https://api.modrinth.com/v2/version/XgC44Ayp", request.RequestUri.AbsoluteUri);
            var metadata = JsonSerializer.Serialize(new
            {
                id = fault == "version" ? "other" : "XgC44Ayp",
                project_id = fault == "project" ? "other" : "jei",
                game_versions = new[] { fault == "game" ? "1.19.4" : "1.20.1" },
                loaders = new[] { fault == "loader" ? "forge" : "fabric" },
                files = new[] { new
                {
                    filename = "jei.jar", primary = true,
                    url = fault == "host" ? "https://cdn.modrinth.com.evil.test/jei.jar" : "https://cdn.modrinth.com/jei.jar",
                    size = fault == "size" ? 33 * 1024 * 1024 : jar.Length,
                    hashes = new { sha512 = fault == "hash" ? new string('0', 128) : Convert.ToHexString(SHA512.HashData(jar)) }
                } }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(metadata) });
        }
    }
}
