// Puts recognized text into whatever has keyboard focus.
//
// Default: put the text on the clipboard, press Ctrl+V, restore the previous
// clipboard. The text is marked so Windows keeps it out of Clipboard History
// and the cloud clipboard. Alternative: synthesize Unicode key events, which
// leaves the clipboard alone; some apps (Windows 11 Notepad among them) garble
// fast input, so characters go in small batches with a pause.
//
// Runs on a worker thread; clipboard calls are marshalled to the UI thread
// because WPF's Clipboard requires STA.

using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace GigaPisar.App;

public enum InsertResult { Done, Blocked }

public static class TextInserter
{
    private const int CharsPerBatch = 8;
    private const int BatchPauseMs = 8;
    private const int ClipboardRestoreDelayMs = 800;
    private const int ErrorAccessDenied = 5;
    private const int VmClipboardSyncMs = 250;
    // A guest reads the shared clipboard later than a local app does: the previous content returns after this.
    private const int VmClipboardRestoreDelayMs = 2500;
    private static readonly SemaphoreSlim ClipboardGate = new(1, 1);

    /// <summary>Leave each dictation on the clipboard as an ordinary copy (the setting).</summary>
    public static bool KeepOnClipboard { get; set; }

    // Virtual machine and remote desktop windows: typed characters never reach the guest, and
    // their shared clipboard skips items marked "keep out of clipboard history".
    private static readonly HashSet<string> VmProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "VirtualBoxVM", "VirtualBox", "vmware-vmx", "vmware", "vmconnect", "mstsc", "msrdc",
        "qemu-system-x86_64", "qemu-system-aarch64", "prl_client_app",
    };

    private static bool ForegroundIsVirtualMachine()
    {
        try
        {
            var fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            Native.GetWindowThreadProcessId(fg, out uint pid);
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            return VmProcesses.Contains(p.ProcessName);
        }
        catch
        {
            return false;
        }
    }

    // Console hosts: Windows Terminal, conhost (cmd, PowerShell, WSL), mintty (Git Bash), PuTTY.
    private static readonly string[] TerminalClasses =
        ["ConsoleWindowClass", "CASCADIA_HOSTING_WINDOW_CLASS", "mintty", "PuTTY", "VirtualConsoleClass"];

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int max);

    private static bool ForegroundIsTerminal()
    {
        try
        {
            var fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            var name = new StringBuilder(128);
            GetClassName(fg, name, name.Capacity);
            return TerminalClasses.Contains(name.ToString());
        }
        catch
        {
            return false;
        }
    }

    /// <param name="spaceFirst">Press Space before pasting: the caret is known to stand right after a word (#19).</param>
    public static InsertResult Insert(string text, InsertMode mode, CancellationToken cancellationToken = default,
        bool spaceFirst = false)
    {
        if (string.IsNullOrEmpty(text)) return InsertResult.Done;
        bool vm = ForegroundIsVirtualMachine();
        if (vm) Log.Write("insert: virtual machine window, pasting a plain copy");
        // In console windows the clipboard is left alone (#21): pasting sits in the clipboard
        // for a moment and then the old contents come back, which in a terminal looks like the
        // buffer "blinking" between the dictation and what was copied before. Typing goes
        // straight to the terminal instead; KeepOnClipboard still means paste and keep.
        bool console = !vm && ForegroundIsTerminal();
        if (!vm && (mode != InsertMode.Paste || (console && !KeepOnClipboard)))
        {
            if (console && mode == InsertMode.Paste) Log.Write("insert: console window, typing without clipboard");
            return Type(spaceFirst ? " " + text : text);
        }
        // Typed, not pasted with the text: some apps trim the edges of a pasted fragment.
        // A blocked window is reported by the paste itself, with the text already on the clipboard.
        if (spaceFirst && !vm
            && Send(new[] { Key(0, ' ', Native.KEYEVENTF_UNICODE), Key(0, ' ', Native.KEYEVENTF_UNICODE | Native.KEYEVENTF_KEYUP) }))
            Thread.Sleep(BatchPauseMs);
        return Paste(text, cancellationToken, plain: vm);
    }

    public static InsertResult Type(string text)
    {
        var inputs = new List<Native.INPUT>(text.Length * 2);
        foreach (char ch in text)
        {
            if (ch == '\n')
            {
                inputs.Add(Key(Native.VK_RETURN, 0, 0));
                inputs.Add(Key(Native.VK_RETURN, 0, Native.KEYEVENTF_KEYUP));
                continue;
            }
            if (ch == '\r') continue;
            inputs.Add(Key(0, ch, Native.KEYEVENTF_UNICODE));
            inputs.Add(Key(0, ch, Native.KEYEVENTF_UNICODE | Native.KEYEVENTF_KEYUP));
        }

        const int batch = CharsPerBatch * 2;
        for (int i = 0; i < inputs.Count; i += batch)
        {
            var slice = inputs.GetRange(i, Math.Min(batch, inputs.Count - i)).ToArray();
            if (!Send(slice)) return InsertResult.Blocked;
            Thread.Sleep(BatchPauseMs);
        }
        return InsertResult.Done;
    }

    public static InsertResult Paste(string text, CancellationToken cancellationToken = default, bool plain = false)
    {
        bool vm = plain;
        plain |= KeepOnClipboard;
        ClipboardGate.Wait(cancellationToken);
        bool restoreOwnsGate = false;
        try
        {
            var ui = Application.Current.Dispatcher;
            cancellationToken.ThrowIfCancellationRequested();
            if (ui.HasShutdownStarted || ui.HasShutdownFinished) return InsertResult.Blocked;
            IDataObject? saved = null;
            uint sequence = 0;

            bool placed = ui.Invoke(() =>
            {
                saved = Snapshot();
                try
                {
                    var data = new DataObject();
                    data.SetData(DataFormats.UnicodeText, text);
                    if (!plain)
                    {
                        // Windows honours these formats: no Clipboard History entry, no cloud sync.
                        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]));
                        data.SetData("CanIncludeInClipboardHistory", new MemoryStream(new byte[4]));
                        data.SetData("CanUploadToCloudClipboard", new MemoryStream(new byte[4]));
                    }
                    Clipboard.SetDataObject(data, true);
                    sequence = Native.GetClipboardSequenceNumber();
                    return true;
                }
                catch (Exception e)
                {
                    Log.Write($"clipboard set failed, typing instead: {e.Message}");
                    return false;
                }
            });
            if (!placed) return Type(text);
            // A VM's shared clipboard syncs to the guest on its own schedule: give it a moment.
            if (plain && !KeepOnClipboard) Thread.Sleep(VmClipboardSyncMs);

            var ok = Send(new[]
            {
                Key(Native.VK_CONTROL, 0, 0),
                Key(Native.VK_V, 0, 0),
                Key(Native.VK_V, 0, Native.KEYEVENTF_KEYUP),
                Key(Native.VK_CONTROL, 0, Native.KEYEVENTF_KEYUP),
            });
            if (!ok) return InsertResult.Blocked;   // our text stays on the clipboard so the user can paste by hand

            // Recording may resume as soon as Ctrl+V is sent. Keep clipboard operations serialized
            // until the target has had time to read it, even when there is no snapshot to restore.
            if (KeepOnClipboard) return InsertResult.Done;   // the dictation stays, as asked
            // A VM's guest gets a longer moment, then the previous clipboard returns there too (#21).
            restoreOwnsGate = true;
            int delay = vm ? VmClipboardRestoreDelayMs : ClipboardRestoreDelayMs;
            // Formats only, never the text (#21: the previous clipboard came back seconds late).
            Log.Write($"clipboard: restore in {delay} ms, vm={vm}, previous={(saved == null ? "none, will clear" : "saved")}");
            _ = RestoreClipboardAsync(ui, saved, sequence, delay, cancellationToken);
            return InsertResult.Done;
        }
        finally
        {
            if (!restoreOwnsGate) ClipboardGate.Release();
        }
    }

    private static async Task RestoreClipboardAsync(Dispatcher ui, IDataObject? saved, uint sequence,
        int delayMs, CancellationToken cancellationToken)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            if (sequence == 0 || ui.HasShutdownStarted || ui.HasShutdownFinished)
            {
                Log.Write($"clipboard: restore skipped, sequence={sequence}");
                return;
            }
            // Send priority: a busy UI thread (the overlay fading out, a settings redraw) must not hold the restore back (#21).
            await ui.InvokeAsync(() =>
            {
                if (cancellationToken.IsCancellationRequested || ui.HasShutdownStarted) return;
                if (Native.GetClipboardSequenceNumber() != sequence)
                {
                    Log.Write($"clipboard: changed by someone else after {clock.ElapsedMilliseconds} ms, left as it is");
                    return;
                }
                // Nothing to give back: still clear it, so the dictation does not linger there.
                if (saved == null) Clipboard.Clear();
                else Clipboard.SetDataObject(saved, true);
                Log.Write($"clipboard: {(saved == null ? "cleared" : "restored")} after {clock.ElapsedMilliseconds} ms");
            }, DispatcherPriority.Send, cancellationToken).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || ui.HasShutdownStarted)
        {
        }
        catch (Exception e)
        {
            Log.Write($"clipboard restore failed: {e.Message}");
        }
        finally
        {
            ClipboardGate.Release();
        }
    }

    /// <summary>
    /// Fallback for apps that do not tell UI Automation what is selected: presses Ctrl+C, reads the copied
    /// text and puts the previous clipboard back. Returns null when nothing was selected (the clipboard did
    /// not change). Call from a worker thread.
    /// </summary>
    public static string? CopySelection(CancellationToken cancellationToken = default)
    {
        try
        {
            ClipboardGate.Wait(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        try
        {
            var ui = Application.Current.Dispatcher;
            if (cancellationToken.IsCancellationRequested || ui.HasShutdownStarted || ui.HasShutdownFinished) return null;
            IDataObject? saved = ui.Invoke(Snapshot);
            uint before = Native.GetClipboardSequenceNumber();
            if (!Send(new[]
                {
                    Key(Native.VK_CONTROL, 0, 0),
                    Key(Native.VK_C, 0, 0),
                    Key(Native.VK_C, 0, Native.KEYEVENTF_KEYUP),
                    Key(Native.VK_CONTROL, 0, Native.KEYEVENTF_KEYUP),
                }))
                return null;

            // The app copies asynchronously; a change of the clipboard sequence number means it did.
            var deadline = DateTime.UtcNow.AddMilliseconds(400);
            while (Native.GetClipboardSequenceNumber() == before && DateTime.UtcNow < deadline)
            {
                if (cancellationToken.IsCancellationRequested) return null;
                Thread.Sleep(15);
            }
            if (Native.GetClipboardSequenceNumber() == before) return null;
            if (cancellationToken.IsCancellationRequested || ui.HasShutdownStarted || ui.HasShutdownFinished) return null;

            return ui.Invoke(() =>
            {
                string? text = null;
                try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); }
                catch (Exception e) { Log.Write($"clipboard read failed: {e.Message}"); }
                try
                {
                    if (saved != null) Clipboard.SetDataObject(saved, true);
                    else Clipboard.Clear();
                }
                catch (Exception e) { Log.Write($"clipboard restore failed: {e.Message}"); }
                return string.IsNullOrWhiteSpace(text) ? null : text;
            });
        }
        finally
        {
            ClipboardGate.Release();
        }
    }

    /// <summary>Deep copy of the current clipboard: the live object belongs to another app and dies when we replace it.</summary>
    private static IDataObject? Snapshot()
    {
        try
        {
            var live = Clipboard.GetDataObject();
            if (live == null) return null;
            var copy = new DataObject();
            int formats = 0;
            foreach (var format in live.GetFormats(false))
            {
                try
                {
                    var value = live.GetData(format, false);
                    if (value == null) continue;
                    copy.SetData(format, value);
                    formats++;
                }
                catch { /* delayed-render or private format: skip it */ }
            }
            return formats > 0 ? copy : null;
        }
        catch (Exception e)
        {
            Log.Write($"clipboard snapshot failed: {e.Message}");
            return null;
        }
    }

    private static bool Send(Native.INPUT[] inputs)
    {
        uint sent = Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Native.INPUT>());
        if (sent == inputs.Length) return true;
        int error = Marshal.GetLastWin32Error();
        Log.Write($"SendInput sent {sent}/{inputs.Length}, error {error}" + (error == ErrorAccessDenied ? " (target runs elevated)" : ""));
        return false;
    }

    // The scan code goes along with the virtual key, as from a real keyboard: virtual machines
    // (VirtualBox) read scan codes and ignore keys that come without one.
    private static Native.INPUT Key(ushort vk, ushort scan, uint flags) => new()
    {
        type = Native.INPUT_KEYBOARD,
        u = new Native.INPUTUNION
        {
            ki = new Native.KEYBDINPUT
            {
                wVk = vk,
                wScan = scan == 0 && vk != 0 && (flags & Native.KEYEVENTF_UNICODE) == 0 ? (ushort)Native.MapVirtualKey(vk, 0) : scan,
                dwFlags = flags,
                dwExtraInfo = Native.PisarInputTag,
            },
        },
    };
}
