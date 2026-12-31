/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Launcher.Infrastructure.Minecraft;

internal enum GameStartupReadinessResult
{
    WindowVisible,
    GameOutputReady,
    ProcessExited
}

internal interface IGameStartupReadinessWaiter
{
    Task<GameStartupReadinessResult> WaitAsync(
        Process process,
        Task gameOutputReady,
        CancellationToken cancellationToken);
}

/// <summary>
/// Waits until the launched Java process owns any visible, non-empty top-level window
/// or its output proves that Minecraft reached a strong initialization milestone.
/// </summary>
internal sealed class GameStartupReadinessWaiter : IGameStartupReadinessWaiter
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private readonly IGameWindowReadinessProbe windowProbe;

    public GameStartupReadinessWaiter(IGameWindowReadinessProbe? windowProbe = null)
    {
        this.windowProbe = windowProbe ?? new WindowsGameWindowReadinessProbe();
    }

    public async Task<GameStartupReadinessResult> WaitAsync(
        Process process,
        Task gameOutputReady,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(gameOutputReady);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (HasExited(process))
                return GameStartupReadinessResult.ProcessExited;

            if (HasVisibleWindow(process))
            {
                // Prefer an exit observed during the same polling turn over a
                // transient window that disappeared while startup was failing.
                return HasExited(process)
                    ? GameStartupReadinessResult.ProcessExited
                    : GameStartupReadinessResult.WindowVisible;
            }

            if (gameOutputReady.IsCompletedSuccessfully)
            {
                return HasExited(process)
                    ? GameStartupReadinessResult.ProcessExited
                    : GameStartupReadinessResult.GameOutputReady;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private bool HasVisibleWindow(Process process)
    {
        try
        {
            return windowProbe.HasVisibleTopLevelWindow(process.Id);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}

internal interface IGameWindowReadinessProbe
{
    bool HasVisibleTopLevelWindow(int processId);
}

internal sealed class WindowsGameWindowReadinessProbe : IGameWindowReadinessProbe
{
    internal static bool IsVisibleGameWindow(IntPtr window, int processId)
    {
        if (!IsVisibleOwnedWindow(window, processId))
            return false;

        var className = new StringBuilder(256);
        return GetClassName(window, className, className.Capacity) > 0
               && (className.ToString().Equals("GLFW30", StringComparison.OrdinalIgnoreCase)
                   || className.ToString().Equals("LWJGL", StringComparison.OrdinalIgnoreCase)
                   || className.ToString().Equals("SDL_app", StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsVisibleOwnedWindow(IntPtr window, int processId)
    {
        if (!OperatingSystem.IsWindows() || window == IntPtr.Zero)
            return false;

        GetWindowThreadProcessId(window, out var ownerProcessId);
        return ownerProcessId == unchecked((uint)processId)
               && IsWindowVisible(window)
               && GetWindowRect(window, out var bounds)
               && bounds.Right > bounds.Left && bounds.Bottom > bounds.Top;
    }

    public bool HasVisibleTopLevelWindow(int processId)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        var found = false;
        EnumWindows(
            (window, _) =>
            {
                if (!IsVisibleOwnedWindow(window, processId))
                {
                    return true;
                }

                found = true;
                return false;
            },
            IntPtr.Zero);
        return found;
    }

    private delegate bool EnumWindowsCallback(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out WindowBounds bounds);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder className, int maxCount);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowBounds
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
