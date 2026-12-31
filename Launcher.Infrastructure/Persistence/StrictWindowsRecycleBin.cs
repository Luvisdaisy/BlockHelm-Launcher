/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

#nullable enable
using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Launcher.Infrastructure.Persistence;

// RecycleItem explicitly targets the shell's Recycle Bin. No delete operation is used.
internal static class StrictWindowsRecycleBin
{
    private static readonly Guid ShellItemId = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
    private static readonly Guid TransferSourceId = new("00adb003-bde9-45c6-8e29-d09f9353e108");
    private static readonly Guid TransferHandler = new("d5e346a1-f753-4932-b403-4574800e2498");
    private static readonly Guid RecycleFolder = new("b7534046-3ecb-4c18-be4e-64cd4cb7d6ac");

    public static void MoveFile(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            Recycle(path);
            return;
        }

        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { Recycle(path); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private static void Recycle(string path)
    {
        object? sourceItem = null, parentItem = null, binItem = null, transfer = null, result = null;
        try
        {
            sourceItem = CreateItem(path);
            parentItem = CreateItem(Path.GetDirectoryName(path) ?? throw new IOException("Missing parent."));
            var folder = RecycleFolder;
            var itemId = ShellItemId;
            Marshal.ThrowExceptionForHR(SHGetKnownFolderItem(ref folder, 0, IntPtr.Zero, ref itemId, out var bin));
            binItem = GetObject(bin);
            var handler = TransferHandler;
            var transferId = TransferSourceId;
            Marshal.ThrowExceptionForHR(((IShellItem)parentItem).BindToHandler(IntPtr.Zero, ref handler,
                ref transferId, out var bound));
            transfer = GetObject(bound);
            var hr = ((ITransferSource)transfer).RecycleItem((IShellItem)sourceItem, (IShellItem)binItem, 0, out var recycled);
            if (recycled != IntPtr.Zero) result = GetObject(recycled);
            Marshal.ThrowExceptionForHR(hr);
            if (result is null || File.Exists(path))
                throw new IOException($"The shell did not confirm recycling. HRESULT=0x{hr:X8}, item={result is not null}.");
        }
        finally
        {
            foreach (var item in new[] { result, transfer, binItem, parentItem, sourceItem })
                if (item is not null && Marshal.IsComObject(item)) Marshal.ReleaseComObject(item);
        }
    }

    private static object CreateItem(string path)
    {
        var id = ShellItemId;
        Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, IntPtr.Zero, ref id, out var pointer));
        return GetObject(pointer);
    }

    private static object GetObject(IntPtr pointer)
    {
        if (pointer == IntPtr.Zero) throw new IOException("The shell returned no item.");
        try { return Marshal.GetObjectForIUnknown(pointer); }
        finally { Marshal.Release(pointer); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid, out IntPtr item);

    [DllImport("shell32.dll", PreserveSig = true)]
    private static extern int SHGetKnownFolderItem(ref Guid folder, uint flags, IntPtr token, ref Guid iid, out IntPtr item);

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, out IntPtr result);
        [PreserveSig] int GetParent(out IntPtr parent);
        [PreserveSig] int GetDisplayName(uint name, out IntPtr text);
        [PreserveSig] int GetAttributes(uint mask, out uint attributes);
        [PreserveSig] int Compare(IntPtr other, uint hint, out int order);
    }

    [ComImport, Guid("00adb003-bde9-45c6-8e29-d09f9353e108"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITransferSource
    {
        [PreserveSig] int Advise(IntPtr sink, out uint cookie);
        [PreserveSig] int Unadvise(uint cookie);
        [PreserveSig] int SetProperties(IntPtr properties);
        [PreserveSig] int OpenItem(IntPtr item, uint flags, ref Guid iid, out IntPtr result);
        [PreserveSig] int MoveItem(IntPtr item, IntPtr destination, IntPtr name, uint flags, out IntPtr result);
        [PreserveSig] int RecycleItem(IShellItem item, IShellItem destination, uint flags, out IntPtr result);
    }
}
