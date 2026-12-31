/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Infrastructure.Minecraft;

namespace Launcher.Tests.Infrastructure.Minecraft;

public sealed class MinecraftVerificationArgumentsTests
{
    [Fact]
    public void UsesExplicitSingleplayerFolderWithoutDroppingSpaces()
    {
        var argument = MinecraftVerificationArguments.Create("verification world");

        Assert.Equal(["--quickPlaySingleplayer", "verification world"], argument.Values);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("..")]
    [InlineData("../world")]
    [InlineData("folder\\world")]
    public void RejectsMissingOrNonFolderIdentifiers(string name)
    {
        Assert.Throws<ArgumentException>(() => MinecraftVerificationArguments.Create(name));
    }
}
