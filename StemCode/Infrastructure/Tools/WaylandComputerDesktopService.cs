using StemCode.Application.Abstractions;

namespace StemCode.Infrastructure.Tools;

// Wayland deliberately has no universal foreign-window identity or input API.
// Use the desktop's consent-based screenshot portal; never fall back to global input.
internal sealed class WaylandComputerDesktopService : IComputerDesktopService
{
    internal static bool IsWayland(string? session, string? display)
        => string.Equals(session, "wayland", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(display);

    public async Task<ComputerDesktopResult> ExecuteAsync(ComputerDesktopRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux() || !IsWayland(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"),
            Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            throw new PlatformNotSupportedException("A local Wayland desktop is required.");
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_CONNECTION")) ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_TTY")))
            throw new PlatformNotSupportedException("Remote desktop sessions are not supported.");

        if (request.Action == "inspect")
            return new ComputerDesktopResult("inspect", 0, 0, -1, -1, "", "",
                "Wayland desktop portal", Backend: "wayland-portal", WindowInputSupported: false);

        if (request.Action != "observe")
            throw new PlatformNotSupportedException("Wayland does not expose a verified target window to this backend. Use computer_screen observe for a user-selected screenshot; automated input is unavailable.");

        request.AuthorizeApplication?.Invoke(null);
        string python = ComputerProcess.FindSystemExecutable("python3");
        byte[] png = await ComputerProcess.RunAsync(python, ["-I", "-c", ScreenshotHelper],
            ComputerImageTransform.MaxSourceBytes, token, timeoutSeconds: 55);
        if (png.Length < 24) throw new InvalidOperationException("Invalid portal image.");
        int width = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16));
        int height = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20));
        png = ComputerImageTransform.FromPng(png, request, width, height);
        return new ComputerDesktopResult("observe", width, height, -1, -1, "", "",
            "User-selected portal screenshot", png, "wayland-portal", false);
    }

    // Keep the request and response on one D-Bus connection. Subscribe before
    // issuing the request so an immediate portal response cannot be missed.
    internal const string ScreenshotHelper = """
        import os
        import stat
        import sys
        import uuid
        from gi.repository import Gio, GLib

        service = 'org.freedesktop.portal.Desktop'
        root = '/org/freedesktop/portal/desktop'
        iface = 'org.freedesktop.portal.Screenshot'
        reqiface = 'org.freedesktop.portal.Request'
        bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
        version = bus.call_sync(
            service, root, 'org.freedesktop.DBus.Properties', 'Get',
            GLib.Variant('(ss)', (iface, 'version')), GLib.VariantType.new('(v)'),
            Gio.DBusCallFlags.NONE, 5000, None).get_child_value(0).get_variant().get_uint32()
        if version < 2:
            raise RuntimeError('Interactive screenshot portal is unavailable')

        token = 'stemcode_' + uuid.uuid4().hex
        sender = bus.get_unique_name()[1:].replace('.', '_')
        expected = root + '/request/' + sender + '/' + token
        loop = GLib.MainLoop()
        response = []

        def received(connection, sender_name, path, interface, signal, parameters, data):
            if path == expected:
                response.append(parameters.unpack())
                loop.quit()

        subscription = bus.signal_subscribe(
            service, reqiface, 'Response', expected, None,
            Gio.DBusSignalFlags.NONE, received, None)

        def expired():
            loop.quit()
            return False

        timer = GLib.timeout_add_seconds(40, expired)
        handle = None
        try:
            options = {'handle_token': GLib.Variant('s', token),
                       'interactive': GLib.Variant('b', True),
                       'modal': GLib.Variant('b', True)}
            handle = bus.call_sync(service, root, iface, 'Screenshot',
                GLib.Variant('(sa{sv})', ('', options)), GLib.VariantType.new('(o)'),
                Gio.DBusCallFlags.NONE, 5000, None).unpack()[0]
            if handle != expected:
                raise RuntimeError('Unexpected portal request identity')
            if not response:
                loop.run()
            if not response or response[0][0] != 0:
                raise RuntimeError('Screenshot cancelled or refused')
            uri = response[0][1].get('uri')
            if not isinstance(uri, str) or not uri.startswith('file:///'):
                raise RuntimeError('Portal did not return a local image')
            path = Gio.File.new_for_uri(uri).get_path()
            if not path or not os.path.isabs(path):
                raise RuntimeError('Invalid portal image path')
            limit = 32 * 1024 * 1024
            fd = os.open(path, os.O_RDONLY | os.O_NONBLOCK | os.O_NOFOLLOW)
            with os.fdopen(fd, 'rb') as image:
                info = os.fstat(image.fileno())
                if not stat.S_ISREG(info.st_mode) or not 0 < info.st_size <= limit:
                    raise RuntimeError('Portal image exceeds size limit')
                data = image.read(limit + 1)
            if len(data) > limit:
                raise RuntimeError('Portal image exceeds size limit')
            sys.stdout.buffer.write(data)
        finally:
            bus.signal_unsubscribe(subscription)
            if GLib.MainContext.default().find_source_by_id(timer):
                GLib.source_remove(timer)
            if not response and handle == expected:
                try:
                    bus.call_sync(service, handle, reqiface, 'Close', None, None,
                                  Gio.DBusCallFlags.NONE, 1000, None)
                except GLib.Error:
                    pass
        """;
}
