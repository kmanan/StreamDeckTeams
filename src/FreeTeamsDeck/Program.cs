using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace FreeTeamsDeck;

internal static class Program
{
    [STAThread]
    private static async Task<int> Main(string[] args)
    {
        if (args.Contains("--self-test", StringComparer.OrdinalIgnoreCase))
            return SelfTest.Run();

        if (args.Contains("--inspect-teams", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine(JsonSerializer.Serialize(TeamsController.Inspect(), JsonOptions.Indented));
            return 0;
        }

        if (args.Contains("--status", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine(JsonSerializer.Serialize(TeamsController.GetStatus(), JsonOptions.Indented));
            return 0;
        }

        var executeIndex = Array.FindIndex(args, value => value.Equals("--execute", StringComparison.OrdinalIgnoreCase));
        if (executeIndex >= 0)
        {
            if (executeIndex + 1 >= args.Length || !Enum.TryParse<TeamsAction>(args[executeIndex + 1], true, out var action))
                throw new ArgumentException("Use --execute followed by a TeamsAction name.");
            var result = TeamsController.Execute(action);
            Console.WriteLine(JsonSerializer.Serialize(result, JsonOptions.Indented));
            return result.Success ? 0 : 2;
        }

        try
        {
            var launch = StreamDeckLaunchArguments.Parse(args);
            using var client = new StreamDeckClient(launch);
            await client.RunAsync();
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write("Fatal: " + ex);
            return 1;
        }
    }
}

internal sealed record StreamDeckLaunchArguments(int Port, string PluginUuid, string RegisterEvent, string Info)
{
    public static StreamDeckLaunchArguments Parse(string[] args)
    {
        static string Value(string[] values, string key)
        {
            var index = Array.FindIndex(values, value => value.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (index < 0 || index + 1 >= values.Length)
                throw new ArgumentException($"Missing Stream Deck launch argument {key}");
            return values[index + 1];
        }

        return new StreamDeckLaunchArguments(
            int.Parse(Value(args, "-port")),
            Value(args, "-pluginUUID"),
            Value(args, "-registerEvent"),
            Value(args, "-info"));
    }
}

internal static class Actions
{
    public const string Prefix = "com.manankakkar.free-teams-controls.";
    public const string Mute = Prefix + "mute";
    public const string Camera = Prefix + "camera";
    public const string Leave = Prefix + "leave";
    public const string Hand = Prefix + "hand";
    public const string Blur = Prefix + "blur";
    public const string Like = Prefix + "like";
    public const string Love = Prefix + "love";
    public const string Applause = Prefix + "applause";
    public const string Laugh = Prefix + "laugh";
    public const string Wow = Prefix + "wow";
}

internal sealed class StreamDeckClient : IDisposable
{
    private readonly StreamDeckLaunchArguments launch;
    private readonly ClientWebSocket socket = new();
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, string> visibleActions = new();
    private readonly CancellationTokenSource stopping = new();
    private TeamsStatus? lastLoggedStatus;

    public StreamDeckClient(StreamDeckLaunchArguments launch) => this.launch = launch;

    public async Task RunAsync()
    {
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{launch.Port}"), stopping.Token);
        await SendAsync(new { @event = launch.RegisterEvent, uuid = launch.PluginUuid });
        Log.Write("Connected to Stream Deck.");

        var polling = PollStateAsync(stopping.Token);
        await ReceiveAsync(stopping.Token);
        stopping.Cancel();
        await IgnoreCancellation(polling);
    }

    private async Task ReceiveAsync(CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        while (!token.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, token);
                if (result.MessageType == WebSocketMessageType.Close)
                    return;
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            using var json = JsonDocument.Parse(message.ToArray());
            var root = json.RootElement;
            var eventName = root.TryGetProperty("event", out var eventValue) ? eventValue.GetString() : null;
            var context = root.TryGetProperty("context", out var contextValue) ? contextValue.GetString() : null;
            var action = root.TryGetProperty("action", out var actionValue) ? actionValue.GetString() : null;

            if (eventName == "willAppear" && context is not null && action is not null)
                visibleActions[context] = action;
            else if (eventName == "willDisappear" && context is not null)
                visibleActions.TryRemove(context, out _);
            else if (eventName == "keyDown" && context is not null && action is not null)
            {
                // Stream Deck can restart a plugin without replaying willAppear first.
                // Remember the key here too so its state is refreshed after the action.
                visibleActions[context] = action;
                _ = HandleKeyAsync(context, action);
            }
        }
    }

    private async Task HandleKeyAsync(string context, string action)
    {
        try
        {
            var control = action switch
            {
                Actions.Mute => TeamsAction.ToggleMute,
                Actions.Camera => TeamsAction.ToggleCamera,
                Actions.Leave => TeamsAction.Leave,
                Actions.Hand => TeamsAction.ToggleHand,
                Actions.Blur => TeamsAction.ToggleBlur,
                Actions.Like => TeamsAction.ReactLike,
                Actions.Love => TeamsAction.ReactLove,
                Actions.Applause => TeamsAction.ReactApplause,
                Actions.Laugh => TeamsAction.ReactLaugh,
                Actions.Wow => TeamsAction.ReactWow,
                _ => TeamsAction.Unknown
            };

            var result = await Task.Run(() => TeamsController.Execute(control));
            if (!result.Success)
            {
                Log.Write($"{control} failed: {result.Message}");
                await SendAsync(new { @event = "showAlert", context });
            }
            else
            {
                Log.Write($"{control}: {result.Message}");
                await Task.Delay(300);
                await UpdateStatesAsync();
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Action {action} crashed: {ex}");
            await SendAsync(new { @event = "showAlert", context });
        }
    }

    private async Task PollStateAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await UpdateStatesAsync();
                await Task.Delay(TimeSpan.FromSeconds(1.5), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Write("State poll failed: " + ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(3), token);
            }
        }
    }

    private async Task UpdateStatesAsync()
    {
        if (visibleActions.IsEmpty)
            return;

        var status = await Task.Run(TeamsController.GetStatus);
        if (status != lastLoggedStatus)
        {
            Log.Write($"Teams state: inCall={status.InCall}, muted={status.IsMuted?.ToString() ?? "unknown"}, cameraOn={status.IsCameraOn?.ToString() ?? "unknown"}");
            lastLoggedStatus = status;
        }
        foreach (var pair in visibleActions.ToArray())
        {
            if (pair.Value == Actions.Mute && status.IsMuted is bool muted)
                await SetStateAsync(pair.Key, muted ? 1 : 0);
            else if (pair.Value == Actions.Camera && status.IsCameraOn is bool cameraOn)
                await SetStateAsync(pair.Key, cameraOn ? 1 : 0);
        }
    }

    private Task SetStateAsync(string context, int state) =>
        SendAsync(new { @event = "setState", context, payload = new { state } });

    private async Task SendAsync(object payload)
    {
        if (socket.State != WebSocketState.Open)
            return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions.Compact);
        await sendLock.WaitAsync(stopping.Token);
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, stopping.Token);
        }
        finally
        {
            sendLock.Release();
        }
    }

    private static async Task IgnoreCancellation(Task task)
    {
        try { await task; } catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        stopping.Cancel();
        socket.Dispose();
        sendLock.Dispose();
        stopping.Dispose();
    }
}

internal enum TeamsAction
{
    Unknown,
    ToggleMute,
    ToggleCamera,
    Leave,
    ToggleHand,
    ToggleBlur,
    ReactLike,
    ReactLove,
    ReactApplause,
    ReactLaugh,
    ReactWow
}

internal sealed record ActionResult(bool Success, string Message);
internal sealed record TeamsStatus(bool InCall, bool? IsMuted, bool? IsCameraOn);
internal sealed record InspectionWindow(string TitleKind, int ControlCount, IReadOnlyList<string> Controls);

internal static class TeamsController
{
    private static readonly object Gate = new();
    private static readonly Regex CoreControlPattern = new(
        "mute|unmute|camera|video|leave|hang up|react|raise|lower.*hand|like|love|applause|laugh|wow|surpris",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static ActionResult Execute(TeamsAction action)
    {
        lock (Gate)
        {
            if (action == TeamsAction.Unknown)
                return new(false, "Unknown action.");

            var call = FindCallWindow();
            if (call is null)
                return new(false, "No active Teams call window was found.");

            return action switch
            {
                TeamsAction.ToggleMute => InvokeOrShortcut(call, new[] { "unmute", "mute" }, VirtualKey.M, "mute"),
                TeamsAction.ToggleCamera => InvokeOrShortcut(call, new[] { "turn camera on", "turn camera off", "camera" }, VirtualKey.O, "camera"),
                TeamsAction.Leave => InvokeOrShortcut(call, new[] { "leave", "hang up", "end call" }, VirtualKey.H, "leave"),
                TeamsAction.ToggleHand => InvokeOrShortcut(call, new[] { "raise hand", "lower hand" }, VirtualKey.K, "hand"),
                TeamsAction.ToggleBlur => ToggleBlur(call),
                TeamsAction.ReactLike => React(call, new[] { "like" }),
                TeamsAction.ReactLove => React(call, new[] { "love", "heart" }),
                TeamsAction.ReactApplause => React(call, new[] { "applause", "clap" }),
                TeamsAction.ReactLaugh => React(call, new[] { "laugh" }),
                TeamsAction.ReactWow => React(call, new[] { "wow", "surprised" }),
                _ => new(false, "Unsupported action.")
            };
        }
    }

    public static TeamsStatus GetStatus()
    {
        lock (Gate)
        {
            var call = FindCallWindow();
            // These are stable IDs on the actual in-call toolbar controls. Reading only
            // these controls avoids stale menu/help text elsewhere in the Teams window.
            // Some Teams builds expose the meeting surface as a separate WebView rather
            // than beneath the Calendar/Chat window, so fall back to the desktop UIA root.
            var microphone = call is null ? null : FindControlByAutomationId(call.Root, "microphone-button");
            microphone ??= FindControlByAutomationId(AutomationElement.RootElement, "microphone-button");
            var camera = call is null ? null : FindControlByAutomationId(call.Root, "video-button");
            camera ??= FindControlByAutomationId(AutomationElement.RootElement, "video-button");
            if (call is null && microphone is null && camera is null)
                return new(false, null, null);

            bool? muted = DetermineActionState(microphone?.Name, "unmute mic", "mute mic");
            bool? cameraOn = DetermineActionState(camera?.Name, "turn camera off", "turn camera on");
            return new(call is not null || microphone is not null || camera is not null, muted, cameraOn);
        }
    }

    internal static bool? DetermineActionState(string? controlName, string trueActionLabel, string falseActionLabel)
    {
        if (string.IsNullOrWhiteSpace(controlName))
            return null;

        var label = Normalize(controlName);
        if (IsMatch(label, trueActionLabel))
            return true;
        if (IsMatch(label, falseActionLabel))
            return false;
        return null;
    }

    public static IReadOnlyList<InspectionWindow> Inspect()
    {
        lock (Gate)
        {
            return GetTeamsWindows()
                .Select(window =>
                {
                    var controls = GetNamedControls(window.Root);
                    return new InspectionWindow(
                        ClassifyTitle(window.Title),
                        controls.Count,
                        controls.Where(control => CoreControlPattern.IsMatch(control.Name))
                            .Select(DescribeControl)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .OrderBy(description => description, StringComparer.OrdinalIgnoreCase)
                            .ToArray());
                })
                .ToArray();
        }
    }

    private static string DescribeControl(NamedControl control)
    {
        try
        {
            var current = control.Element.Current;
            var patterns = control.Element.GetSupportedPatterns()
                .Select(pattern => pattern.ProgrammaticName.Replace("PatternIdentifiers.Pattern", string.Empty))
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
            var toggleState = control.Element.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle)
                ? ((TogglePattern)toggle).Current.ToggleState.ToString()
                : "not-supported";
            return $"Name='{current.Name}'; AutomationId='{current.AutomationId}'; " +
                   $"Type='{current.ControlType.ProgrammaticName}'; Class='{current.ClassName}'; " +
                   $"Framework='{current.FrameworkId}'; Visible={!current.IsOffscreen}; Enabled={current.IsEnabled}; " +
                   $"ToggleState={toggleState}; Patterns=[{string.Join(",", patterns)}]";
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
        {
            return $"Name='{control.Name}'; unavailable during inspection";
        }
    }

    private static ActionResult InvokeOrShortcut(TeamsWindow call, string[] names, VirtualKey key, string label)
    {
        var target = FindControl(call.Root, names);
        if (target is not null && Invoke(target.Element))
            return new(true, $"Invoked the Teams {label} control through UI Automation.");

        if (SendTeamsShortcut(call.Handle, key))
            return new(true, $"Sent Teams' Ctrl+Shift+{key} {label} shortcut.");

        return new(false, $"Teams' {label} control was unavailable and its shortcut could not be sent.");
    }

    private static ActionResult React(TeamsWindow call, string[] desiredNames)
    {
        var reactionButton = FindControl(call.Root, new[] { "reactions", "react" });
        if (reactionButton is null)
            return new(false, "The Teams reactions button is not exposed in the current meeting toolbar.");

        if (!ExpandOrInvoke(reactionButton.Element))
            return new(false, "The Teams reactions menu could not be opened.");

        Thread.Sleep(250);
        foreach (var window in GetTeamsWindows().OrderByDescending(item => item.Handle == call.Handle))
        {
            var reaction = FindControl(window.Root, desiredNames);
            if (reaction is not null && !ReferenceEquals(reaction.Element, reactionButton.Element) && Invoke(reaction.Element))
                return new(true, $"Sent the {desiredNames[0]} reaction.");
        }

        return new(false, $"The {desiredNames[0]} reaction was not found after opening the reactions menu.");
    }

    private static ActionResult ToggleBlur(TeamsWindow call)
    {
        var direct = FindControl(call.Root, new[] { "blur background", "background blur", "blur" });
        if (direct is not null && Invoke(direct.Element))
            return new(true, "Invoked the Teams background blur control.");

        var more = FindControl(call.Root, new[] { "more", "view more" });
        if (more is not null)
        {
            ExpandOrInvoke(more.Element);
            Thread.Sleep(200);
        }

        foreach (var window in GetTeamsWindows().OrderByDescending(item => item.Handle == call.Handle))
        {
            var effects = FindControl(window.Root, new[] { "video effects and settings", "background effects", "effects and avatars" });
            if (effects is null || !Invoke(effects.Element))
                continue;
            Thread.Sleep(350);
            break;
        }

        foreach (var window in GetTeamsWindows().OrderByDescending(item => item.Handle == call.Handle))
        {
            var blur = FindControl(window.Root, new[] { "blur background", "background blur", "blur" });
            if (blur is null)
                continue;
            if (IsSelected(blur.Element))
            {
                var none = FindControl(window.Root, new[] { "none", "no background" });
                if (none is not null && Invoke(none.Element))
                    return new(true, "Turned background blur off.");
            }
            else if (Invoke(blur.Element))
            {
                return new(true, "Turned background blur on.");
            }
        }

        return new(false, "Teams did not expose a background blur choice through UI Automation.");
    }

    private static bool IsSelected(AutomationElement element)
    {
        try
        {
            if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection))
                return ((SelectionItemPattern)selection).Current.IsSelected;
            if (element.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle))
                return ((TogglePattern)toggle).Current.ToggleState == ToggleState.On;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
        {
            Log.Write("UI Automation selection read failed: " + ex.Message);
        }
        return false;
    }

    private static TeamsWindow? FindCallWindow()
    {
        var windows = GetTeamsWindows();
        foreach (var window in windows)
        {
            var names = GetNamedControls(window.Root).Select(item => Normalize(item.Name)).ToArray();
            if (names.Any(name => IsMatch(name, "leave") || name.Contains("hang up") || name.Contains("end call")))
                return window;
        }

        return windows
            .OrderByDescending(window => ScoreTitle(window.Title))
            .FirstOrDefault(window => ScoreTitle(window.Title) > 0);
    }

    private static List<TeamsWindow> GetTeamsWindows()
    {
        var teamsProcessIds = Process.GetProcessesByName("ms-teams").Select(process => process.Id).ToHashSet();
        var windows = new List<TeamsWindow>();
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle))
                return true;
            var title = GetTitle(handle);
            GetWindowThreadProcessId(handle, out var processId);
            if (!teamsProcessIds.Contains((int)processId) &&
                !title.Contains("Microsoft Teams", StringComparison.OrdinalIgnoreCase))
                return true;
            var root = AutomationElement.FromHandle(handle);
            if (root is null)
                return true;
            windows.Add(new TeamsWindow(handle, title, root));
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    private static IReadOnlyList<NamedControl> GetNamedControls(AutomationElement root)
    {
        try
        {
            // New Teams exposes portions of its WebView toolbar as custom/group elements,
            // not consistently as UIA Button elements. Scan the full control view and
            // invoke only elements that actually advertise an invokable pattern.
            var elements = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
            var result = new List<NamedControl>(elements.Count);
            foreach (AutomationElement element in elements)
            {
                try
                {
                    var current = element.Current;
                    var name = current.Name;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        var actionable = element.TryGetCurrentPattern(InvokePattern.Pattern, out _) ||
                            element.TryGetCurrentPattern(TogglePattern.Pattern, out _) ||
                            element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out _);
                        result.Add(new NamedControl(name, current.AutomationId, element, !current.IsOffscreen, current.IsEnabled, actionable));
                    }
                }
                catch (ElementNotAvailableException) { }
            }
            return result;
        }
        catch (ElementNotAvailableException)
        {
            return Array.Empty<NamedControl>();
        }
    }

    private static NamedControl? FindControlByAutomationId(AutomationElement root, string automationId)
    {
        try
        {
            var elements = root.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
            foreach (AutomationElement element in elements)
            {
                try
                {
                    var current = element.Current;
                    if (current.IsOffscreen || !current.IsEnabled || string.IsNullOrWhiteSpace(current.Name))
                        continue;

                    var actionable = element.TryGetCurrentPattern(InvokePattern.Pattern, out _) ||
                        element.TryGetCurrentPattern(TogglePattern.Pattern, out _) ||
                        element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out _);
                    if (actionable)
                        return new NamedControl(current.Name, current.AutomationId, element, true, true, true);
                }
                catch (ElementNotAvailableException) { }
            }
            return null;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
        {
            return null;
        }
    }

    private static NamedControl? FindControl(AutomationElement root, IReadOnlyList<string> desiredNames)
    {
        var controls = GetNamedControls(root);
        foreach (var desired in desiredNames)
        {
            var normalizedDesired = Normalize(desired);
            var exact = controls.FirstOrDefault(control => IsMatch(Normalize(control.Name), normalizedDesired));
            if (exact is not null)
                return exact;
        }
        foreach (var desired in desiredNames)
        {
            var normalizedDesired = Normalize(desired);
            var partial = controls.FirstOrDefault(control => Normalize(control.Name).Contains(normalizedDesired));
            if (partial is not null)
                return partial;
        }
        return null;
    }

    private static bool Invoke(AutomationElement element)
    {
        try
        {
            if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke))
            {
                ((InvokePattern)invoke).Invoke();
                return true;
            }
            if (element.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle))
            {
                ((TogglePattern)toggle).Toggle();
                return true;
            }
            if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var select))
            {
                ((SelectionItemPattern)select).Select();
                return true;
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
        {
            Log.Write("UI Automation invoke failed: " + ex.Message);
        }
        return false;
    }

    private static bool ExpandOrInvoke(AutomationElement element)
    {
        try
        {
            if (element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expand))
            {
                ((ExpandCollapsePattern)expand).Expand();
                return true;
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
        {
            Log.Write("UI Automation expand failed: " + ex.Message);
        }
        return Invoke(element);
    }

    private static bool SendTeamsShortcut(IntPtr teamsWindow, VirtualKey key)
    {
        var previous = GetForegroundWindow();
        if (!ForceForeground(teamsWindow))
            return false;

        Thread.Sleep(60);
        SendChord(VirtualKey.Control, VirtualKey.Shift, key);
        Thread.Sleep(60);
        if (previous != IntPtr.Zero && previous != teamsWindow)
            ForceForeground(previous);
        return true;
    }

    private static bool ForceForeground(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
            return false;
        var foreground = GetForegroundWindow();
        var foregroundThread = GetWindowThreadProcessId(foreground, out _);
        var currentThread = GetCurrentThreadId();
        var attached = foregroundThread != 0 && foregroundThread != currentThread &&
                       AttachThreadInput(currentThread, foregroundThread, true);
        try
        {
            ShowWindow(handle, ShowWindowCommand.Restore);
            BringWindowToTop(handle);
            return SetForegroundWindow(handle);
        }
        finally
        {
            if (attached)
                AttachThreadInput(currentThread, foregroundThread, false);
        }
    }

    private static void SendChord(params VirtualKey[] keys)
    {
        var inputs = new List<Input>();
        inputs.AddRange(keys.Select(key => Input.Key((ushort)key, false)));
        inputs.AddRange(keys.Reverse().Select(key => Input.Key((ushort)key, true)));
        var sent = SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<Input>());
        if (sent != inputs.Count)
            Log.Write($"SendInput sent {sent} of {inputs.Count} keyboard events.");
    }

    private static string GetTitle(IntPtr handle)
    {
        var length = GetWindowTextLength(handle);
        var builder = new StringBuilder(length + 1);
        GetWindowText(handle, builder, builder.Capacity);
        return builder.ToString();
    }

    private static int ScoreTitle(string title)
    {
        var normalized = Normalize(title);
        if (!normalized.Contains("microsoft teams")) return 0;
        if (normalized.StartsWith("calendar |") || normalized.StartsWith("chat |") || normalized.StartsWith("activity |")) return 1;
        return 10;
    }

    private static string ClassifyTitle(string title) => ScoreTitle(title) >= 10 ? "probable-call" : "main-teams";
    private static string Normalize(string value) => Regex.Replace(value.Trim().ToLowerInvariant(), "\\s+", " ");
    private static bool IsMatch(string value, string desired) => value.Equals(desired, StringComparison.OrdinalIgnoreCase) || value.StartsWith(desired + " ", StringComparison.OrdinalIgnoreCase);

    private sealed record TeamsWindow(IntPtr Handle, string Title, AutomationElement Root);
    private sealed record NamedControl(
        string Name,
        string AutomationId,
        AutomationElement Element,
        bool IsVisible,
        bool IsEnabled,
        bool IsActionable);

    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr handle, StringBuilder text, int maxCount);
    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr handle);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr handle);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr handle, ShowWindowCommand command);
    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool attachInput);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    private enum ShowWindowCommand { Restore = 9 }
    private enum VirtualKey : ushort { Control = 0x11, Shift = 0x10, H = 0x48, K = 0x4B, M = 0x4D, O = 0x4F }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
        public static Input Key(ushort key, bool keyUp) => new()
        {
            Type = 1,
            Union = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = key, Flags = keyUp ? 2u : 0u } }
        };
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }
}

internal static class SelfTest
{
    public static int Run()
    {
        var failures = new List<string>();
        try
        {
            var parsed = StreamDeckLaunchArguments.Parse(new[]
            {
                "-port", "1234", "-pluginUUID", "test.plugin", "-registerEvent", "registerPlugin", "-info", "{}"
            });
            if (parsed.Port != 1234 || parsed.PluginUuid != "test.plugin" || parsed.RegisterEvent != "registerPlugin")
                failures.Add("Launch argument parser returned unexpected values.");
        }
        catch (Exception ex)
        {
            failures.Add("Launch argument parser threw: " + ex.Message);
        }

        var actionIds = new[] { Actions.Mute, Actions.Camera, Actions.Leave, Actions.Hand, Actions.Blur, Actions.Like, Actions.Love, Actions.Applause, Actions.Laugh, Actions.Wow };
        if (actionIds.Distinct(StringComparer.Ordinal).Count() != actionIds.Length)
            failures.Add("Action UUIDs are not unique.");

        if (TeamsController.DetermineActionState("Mute mic (Ctrl+Shift+M)", "unmute mic", "mute mic") != false)
            failures.Add("Mute-state parser did not recognize the live microphone action.");

        if (TeamsController.DetermineActionState("Unmute mic (Ctrl+Shift+M)", "unmute mic", "mute mic") != true)
            failures.Add("Mute-state parser did not recognize the muted microphone action.");

        if (TeamsController.DetermineActionState("Hold Ctrl+Space to temporarily unmute", "unmute mic", "mute mic") is not null)
            failures.Add("Mute-state parser accepted unrelated Teams text.");

        if (failures.Count == 0)
        {
            Console.WriteLine("Self-test passed.");
            return 0;
        }

        foreach (var failure in failures)
            Console.Error.WriteLine(failure);
        return 1;
    }
}

internal static class Log
{
    private static readonly object Gate = new();
    private static readonly string Path = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Elgato", "StreamDeck", "logs", "com.manankakkar.free-teams-controls0.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                File.AppendAllText(Path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
            }
        }
        catch { }
    }
}

internal static class JsonOptions
{
    public static readonly JsonSerializerOptions Compact = new(JsonSerializerDefaults.Web);
    public static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { WriteIndented = true };
}
