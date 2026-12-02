using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StemCode.Application.Abstractions;

namespace StemCode.Infrastructure.Tools;

internal static class ComputerAccessibility
{
    internal const int MaxNodes = 60;
    internal const int MaxDepth = 6;
    internal static ComputerElement? Create(string path, string name, string role, int x, int y, int width, int height,
        int depth, bool enabled, int windowWidth, int windowHeight)
    {
        name = Clean(name);
        role = Clean(role);
        if (role.Length == 0 || role.Contains("password", StringComparison.OrdinalIgnoreCase) ||
            role.Contains("secure", StringComparison.OrdinalIgnoreCase) ||
            width <= 0 || height <= 0 || x < 0 || y < 0 ||
            (long)x + width > windowWidth || (long)y + height > windowHeight)
            return null;

        // No arbitrary accessibility actions or editable values; only verified point clicks.
        string normalized = role.ToLowerInvariant();
        bool clickable = enabled && name.Length > 0 && normalized is
            ("button" or "push button" or "toggle button" or "check box" or "checkbox" or "radio button" or
             "radiobutton" or "link" or "hyperlink" or "menu item" or "menuitem" or "tab item" or "tabitem" or
             "page tab" or "list item" or "listitem" or "axbutton" or "axcheckbox" or "axradiobutton" or
             "axlink" or "axmenuitem" or "axpop upbutton" or "axpopupbutton" or "axdisclosuretriangle");
        string identity = FormattableString.Invariant($"{path}|{name}|{role}|{x}|{y}|{width}|{height}");
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24];
        return new ComputerElement(id, name, role, x, y, width, height, depth, clickable, path);
    }

    internal static (int X, int Y) Resolve(IReadOnlyList<ComputerElement> elements, ComputerDesktopRequest request)
    {
        var matches = elements.Where(e => e.Id == request.ElementId && e.Name == request.ElementName &&
            e.Role == request.ElementRole && e.Clickable).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException("The selected element is stale, ambiguous, or not clickable. Inspect the accessibility tree again.");
        ComputerElement element = matches[0];
        return (element.X + element.Width / 2, element.Y + element.Height / 2);
    }

    private static string Clean(string text)
    {
        string value = new(text.Where(c => !char.IsControl(c)).Take(120).ToArray());
        return value.Trim();
    }

    internal static async Task<IReadOnlyList<ComputerElement>> WindowsAsync(ulong handle, uint pid,
        int originX, int originY, int width, int height, CancellationToken token)
    {
        string path = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        string command = Convert.ToBase64String(Encoding.Unicode.GetBytes(WindowsHelper));
        string input = FormattableString.Invariant($"{handle},{pid}");
        byte[] json = await ComputerProcess.RunAsync(path, ["-NoLogo", "-NoProfile", "-NonInteractive",
            "-EncodedCommand", command], 65_536, token, input, timeoutSeconds: 12);
        return Parse(json, originX, originY, width, height);
    }

    internal static async Task<IReadOnlyList<ComputerElement>> LinuxAsync(uint pid, string title,
        int originX, int originY, int width, int height, CancellationToken token)
    {
        // Untrusted titles are sent as data on standard input, never interpolated into the helper.
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("pid", pid);
            writer.WriteString("title", title);
            writer.WriteEndObject();
        }
        string input = Encoding.UTF8.GetString(stream.ToArray());
        byte[] json = await ComputerProcess.RunAsync(ComputerProcess.FindSystemExecutable("python3"),
            ["-I", "-c", LinuxHelper], 65_536, token, input, timeoutSeconds: 12);
        return Parse(json, originX, originY, width, height);
    }

    internal static async Task InvokeWindowsButtonAsync(ComputerBackgroundTarget target, ComputerElement element,
        int originX, int originY, CancellationToken token)
    {
        string path = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(WindowsInvokeHelper));
        await ComputerProcess.RunAsync(path, ["-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", encoded],
            4096, token, MakeInvokePayload(target, element, originX, originY), timeoutSeconds: 12);
    }

    internal static async Task InvokeLinuxButtonAsync(ComputerBackgroundTarget target, ComputerElement element,
        int originX, int originY, CancellationToken token)
    {
        await ComputerProcess.RunAsync(ComputerProcess.FindSystemExecutable("python3"),
            ["-I", "-c", LinuxInvokeHelper], 4096, token,
            MakeInvokePayload(target, element, originX, originY), timeoutSeconds: 12);
    }

    private static string MakeInvokePayload(ComputerBackgroundTarget target, ComputerElement element, int ox, int oy)
    {
        string[] parts = target.WindowId.Split(':');
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("pid", int.Parse(parts[0], CultureInfo.InvariantCulture));
            writer.WriteString("handle", parts[1]);
            writer.WriteString("title", target.Title);
            writer.WriteString("path", element.NativePath);
            writer.WriteString("name", element.Name);
            writer.WriteString("role", element.Role);
            writer.WriteNumber("x", checked(ox + element.X));
            writer.WriteNumber("y", checked(oy + element.Y));
            writer.WriteNumber("w", element.Width);
            writer.WriteNumber("h", element.Height);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    internal const string WindowsInvokeHelper = """
        $ErrorActionPreference = 'Stop'
        [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
        Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
        $data = [Console]::In.ReadToEnd() | ConvertFrom-Json
        $root = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]::new([long]$data.handle))
        if ($null -eq $root -or $root.Current.ProcessId -ne $data.pid) { throw 'Window identity changed' }
        $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
        $node = $root
        $parts = $data.path.Split('.')
        if ($parts[0] -ne '0' -or $parts.Length -gt 7) { throw 'Invalid element path' }
        foreach ($part in ($parts | Select-Object -Skip 1)) {
            $index = [int]$part
            if ($index -lt 0 -or $index -ge 60) { throw 'Invalid element path' }
            if ($node.Current.IsPassword -or $node.Current.ProcessId -ne $data.pid) { throw 'Invalid ancestor' }
            $node = $walker.GetFirstChild($node)
            for ($i=0; $i -lt $index -and $null -ne $node; $i++) { $node = $walker.GetNextSibling($node) }
            if ($null -eq $node) { throw 'Element disappeared' }
        }
        $current = $node.Current
        $name = [string]$current.Name
        $name = ($name.Substring(0,[Math]::Min(120,$name.Length)) -replace '\p{Cc}', '').Trim()
        $role = ([string]$current.ControlType.ProgrammaticName).Replace('ControlType.','')
        $rect = $current.BoundingRectangle
        if ($current.ProcessId -ne $data.pid -or $current.IsPassword -or -not $current.IsEnabled -or
            $current.IsOffscreen -or $role -cne 'Button' -or $role -cne $data.role -or $name -cne $data.name -or
            [int][Math]::Floor($rect.X) -ne $data.x -or [int][Math]::Floor($rect.Y) -ne $data.y -or
            [int][Math]::Floor($rect.Width) -ne $data.w -or [int][Math]::Floor($rect.Height) -ne $data.h) { throw 'Element changed' }
        $pattern = $null
        if (-not $node.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) { throw 'Native invoke unavailable' }
        ([System.Windows.Automation.InvokePattern]$pattern).Invoke()
        """;

    internal const string LinuxInvokeHelper = """
        import json
        import sys
        import unicodedata
        import gi
        gi.require_version('Atspi', '2.0')
        from gi.repository import Atspi
        Atspi.init()
        data = json.load(sys.stdin)
        desktop = Atspi.get_desktop(0)
        roots = []
        for i in range(min(desktop.get_child_count(), 256)):
            app = desktop.get_child_at_index(i)
            if app is None or app.get_process_id() != data['pid']:
                continue
            for j in range(min(app.get_child_count(), 128)):
                window = app.get_child_at_index(j)
                if window is not None and window.get_name() == data['title']:
                    roots.append(window)
        if len(roots) != 1:
            raise RuntimeError('Cannot uniquely identify the application window')
        node = roots[0]
        parts = data['path'].split('.')
        if not parts or parts[0] != '0' or len(parts) > 7:
            raise RuntimeError('Invalid element path')
        for part in parts[1:]:
            role = (node.get_role_name() or '').lower()
            if 'password' in role or 'secure' in role or node.get_process_id() != data['pid']:
                raise RuntimeError('Invalid ancestor')
            index = int(part)
            if not 0 <= index < min(node.get_child_count(), 60):
                raise RuntimeError('Element disappeared')
            node = node.get_child_at_index(index)
            if node is None:
                raise RuntimeError('Element disappeared')
        role = node.get_role_name() or ''
        name = ''.join(c for c in (node.get_name() or '')[:120] if unicodedata.category(c) != 'Cc').strip()
        state = node.get_state_set()
        if node.get_process_id() != data['pid'] or role.lower() not in ('push button', 'button') or role != data['role'] or name != data['name']:
            raise RuntimeError('Element identity changed')
        for required in (Atspi.StateType.SHOWING, Atspi.StateType.VISIBLE, Atspi.StateType.ENABLED, Atspi.StateType.SENSITIVE):
            if not state.contains(required):
                raise RuntimeError('Element is not available')
        component = node.get_component_iface()
        if component is None:
            raise RuntimeError('Element has no bounds')
        rect = component.get_extents(Atspi.CoordType.SCREEN)
        if (rect.x, rect.y, rect.width, rect.height) != (data['x'], data['y'], data['w'], data['h']):
            raise RuntimeError('Element geometry changed')
        action = node.get_action_iface()
        if action is None:
            raise RuntimeError('Native button action unavailable')
        count = action.get_n_actions()
        if count < 1 or count > 32:
            raise RuntimeError('Invalid action count')
        choices = [i for i in range(count) if (action.get_action_name(i) or '').lower() in ('click', 'press', 'activate')]
        if len(choices) != 1 or not action.do_action(choices[0]):
            raise RuntimeError('Native button action unavailable or failed')
        """;

    private static IReadOnlyList<ComputerElement> Parse(byte[] json, int ox, int oy, int width, int height)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Invalid accessibility response.");
        List<ComputerElement> elements = [];
        foreach (JsonElement item in document.RootElement.EnumerateArray().Take(MaxNodes))
        {
            if (!item.TryGetProperty("path", out var path) || !item.TryGetProperty("name", out var name) ||
                !item.TryGetProperty("role", out var role) || !item.TryGetProperty("x", out var x) ||
                !item.TryGetProperty("y", out var y) || !item.TryGetProperty("w", out var w) ||
                !item.TryGetProperty("h", out var h) || !item.TryGetProperty("depth", out var depth) ||
                !item.TryGetProperty("enabled", out var enabled)) continue;
            if (!x.TryGetInt32(out int left) || !y.TryGetInt32(out int top) ||
                !w.TryGetInt32(out int ew) || !h.TryGetInt32(out int eh) || !depth.TryGetInt32(out int d) ||
                d < 0 || d > MaxDepth || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) continue;
            ComputerElement? node = Create(path.GetString() ?? "", name.GetString() ?? "", role.GetString() ?? "",
                checked(left - ox), checked(top - oy), ew, eh, d, enabled.GetBoolean(), width, height);
            if (node is not null) elements.Add(node);
        }
        return elements;
    }

    internal const string WindowsHelper = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
        $parts = [Console]::In.ReadToEnd().Trim().Split(',')
        $handle = [IntPtr]::new([long]$parts[0])
        $owner = [uint32]$parts[1]
        $root = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
        if ($null -eq $root -or $root.Current.ProcessId -ne $owner) { throw 'Window identity changed' }
        $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
        $nodes = [Collections.Generic.List[object]]::new()
        $script:visited = 0
        function Visit($node, [int]$depth, [string]$path) {
            if ($null -eq $node -or $depth -gt 6 -or $script:visited -ge 60) { return }
            $script:visited++
            $current = $node.Current
            if ($current.IsPassword -or $current.ProcessId -ne $owner) { return }
            $name = [string]$current.Name
            $role = ([string]$current.ControlType.ProgrammaticName).Replace('ControlType.','')
            $rect = $current.BoundingRectangle
            if (-not $current.IsOffscreen -and -not $rect.IsEmpty) {
                $nodes.Add(@{path=$path;name=$name.Substring(0,[Math]::Min(120,$name.Length));role=$role;
                    x=[int][Math]::Floor($rect.X);y=[int][Math]::Floor($rect.Y);
                    w=[int][Math]::Floor($rect.Width);h=[int][Math]::Floor($rect.Height);
                    depth=$depth;enabled=[bool]$current.IsEnabled})
            }
            if ($depth -ge 6) { return }
            $child = $walker.GetFirstChild($node)
            $i = 0
            while ($null -ne $child -and $script:visited -lt 60 -and $i -lt 60) {
                Visit $child ($depth+1) ($path + '.' + $i)
                $child = $walker.GetNextSibling($child)
                $i++
            }
        }
        Visit $root 0 '0'
        ConvertTo-Json -InputObject @($nodes.ToArray()) -Depth 4 -Compress
        """;

    internal const string LinuxHelper = """
        import json
        import sys
        import gi
        gi.require_version('Atspi', '2.0')
        from gi.repository import Atspi
        Atspi.init()
        data = json.load(sys.stdin)
        desktop = Atspi.get_desktop(0)
        roots = []
        for i in range(min(desktop.get_child_count(), 256)):
            app = desktop.get_child_at_index(i)
            if app is None or app.get_process_id() != data['pid']:
                continue
            for j in range(min(app.get_child_count(), 128)):
                window = app.get_child_at_index(j)
                if window is not None and window.get_name() == data['title']:
                    roots.append(window)
        if len(roots) != 1:
            raise RuntimeError('Cannot uniquely identify accessible X11 window')
        nodes = []
        visited = 0
        def visit(node, depth, path):
            global visited
            if node is None or depth > 6 or visited >= 60:
                return
            visited += 1
            role = node.get_role_name() or ''
            if 'password' in role.lower() or 'secure' in role.lower():
                return
            state = node.get_state_set()
            if state.contains(Atspi.StateType.SHOWING) and state.contains(Atspi.StateType.VISIBLE):
                component = node.get_component_iface()
                if component is not None:
                    rect = component.get_extents(Atspi.CoordType.SCREEN)
                    nodes.append(dict(path=path, name=(node.get_name() or '')[:120], role=role[:120],
                                      x=rect.x, y=rect.y, w=rect.width, h=rect.height, depth=depth,
                                      enabled=state.contains(Atspi.StateType.ENABLED) and state.contains(Atspi.StateType.SENSITIVE)))
            if depth < 6:
                for i in range(min(node.get_child_count(), 60)):
                    if visited >= 60:
                        break
                    visit(node.get_child_at_index(i), depth + 1, path + '.' + str(i))
        visit(roots[0], 0, '0')
        print(json.dumps(nodes, ensure_ascii=True))
        """;
}
