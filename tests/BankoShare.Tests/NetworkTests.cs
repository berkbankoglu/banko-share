using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using BankoShare.Core;

/// <summary>Real TLS over loopback. No discovery broadcasts and no OS input.</summary>
internal static class NetworkTests
{
    // Like a dispatcher, continuations posted here run with this context installed.
    private sealed class WindowContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) => base.Post(s =>
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try { callback(s); }
            finally { SetSynchronizationContext(previous); }
        }, state);
    }

    public static async Task<int> Run()
    {
        var s = new Suite();
        await s.TestAsync("Remote mouse-up does not depend on the pairing window's dispatcher", async () =>
        {
            using var a = Node.Create("A"); using var b = Node.Create("B");
            var ui = new WindowContext();
            var previous = SynchronizationContext.Current;
            Task<string> pairing;
            SynchronizationContext.SetSynchronizationContext(ui);
            try { pairing = a.Network.PairAsync(b.Endpoint, b.Network.OpenPairing().Code, Timeout()); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
            await pairing;
            await T.Eventually(() => b.Network.IsConnected(a.Id), "linked");
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            a.Network.FrameReceived += (_, frame) =>
            {
                if (frame.Type == FrameType.Input && frame.AsInput() is { Kind: EventKind.Button, B: 0 })
                    release.TrySetResult(SynchronizationContext.Current != ui);
            };
            b.Network.Send(a.Id, Frame.Input(new(EventKind.Button, 1, 1)));
            b.Network.Send(a.Id, Frame.Input(new(EventKind.Button, 1, 0)));
            T.Check(await release.Task.WaitAsync(Timeout()), "Mouse-up queued on the window thread");
        });
        await s.TestAsync("Pairing with the short code connects both devices and pins each other", async () =>
        {
            using var a = Node.Create("A"); using var b = Node.Create("B");
            var code = b.Network.OpenPairing().Code;
            T.Equal(b.Id, await a.Network.PairAsync(b.Endpoint, code, Timeout()), "Paired id");
            await T.Eventually(() => a.Network.IsConnected(b.Id) && b.Network.IsConnected(a.Id), "both linked");
            T.Check(a.Network.Directory.IsPaired(b.Id) && b.Network.Directory.IsPaired(a.Id), "Not remembered");
            T.Check(b.Network.CurrentPairing == null, "Code still usable after pairing");
            List<Frame> received = []; b.Network.FrameReceived += (_, f) => { lock (received) received.Add(f); };
            for (var i = 0; i < 200; i++) a.Network.Send(b.Id, Frame.Input(new(EventKind.Key, 1 + i % 200, i % 2)));
            await T.Eventually(() => { lock (received) return received.Count == 200; }, "200 frames");
            lock (received) T.Check(received.Select(f => f.AsInput().A).SequenceEqual(Enumerable.Range(0, 200).Select(i => 1 + i % 200)), "Order changed");
        });
        await s.TestAsync("A wrong secret is rejected and five wrong guesses burn the code", async () =>
        {
            using var a = Node.Create("A"); using var b = Node.Create("B");
            var code = b.Network.OpenPairing().Code;
            var wrong = code[..^1] + (code[^1] == '0' ? '1' : '0');
            for (var i = 0; i < PeerNetwork.MaxPairingAttempts; i++)
                await T.ThrowsAsync<AuthenticationException>(() => a.Network.PairAsync(b.Endpoint, wrong, Timeout()));
            T.Check(!b.Network.Directory.IsPaired(a.Id) && !a.Network.Directory.IsPaired(b.Id), "Wrong code paired");
            T.Check(b.Network.CurrentPairing == null, "Code survived brute force");
            await T.ThrowsAsync<AuthenticationException>(() => a.Network.PairAsync(b.Endpoint, code, Timeout()));
        });
        await s.TestAsync("A relay in the middle cannot pair even when it passes on the right code", async () =>
        {
            using var a = Node.Create("A"); using var b = Node.Create("B"); using var relay = DeviceIdentity.CreateEphemeral();
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            // Terminates A's TLS with its own certificate, opens its own TLS to B and copies every frame both ways.
            var relaying = Task.Run(async () =>
            {
                using var inbound = await listener.AcceptTcpClientAsync();
                var (fromA, _) = await PeerLink.AcceptAsync(inbound, relay, Timeout());
                var (outbound, toB, _) = await PeerLink.ConnectAsync(b.Endpoint, relay, _ => true, Timeout());
                using (outbound)
                {
                    async Task Pump(Stream from, Stream to)
                    {
                        try { while (true) await Frame.WriteAsync(to, await Frame.ReadAsync(from, Timeout()), Timeout()); }
                        catch (Exception) { from.Dispose(); to.Dispose(); }
                    }
                    await Task.WhenAll(Pump(fromA, toB), Pump(toB, fromA));
                }
            });
            var code = b.Network.OpenPairing().Code;
            await T.ThrowsAsync<AuthenticationException>(() => a.Network.PairAsync(new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port), code, Timeout()));
            await Task.WhenAny(relaying, Task.Delay(5000));
            listener.Stop();
            T.Check(a.Network.Directory.All.Count == 0 && b.Network.Directory.All.Count == 0, "Someone pinned the relay");
            T.Check(b.Network.CurrentPairing != null, "One relayed attempt must not burn the code");
            await a.Network.PairAsync(b.Endpoint, code, Timeout());
            T.Check(a.Network.Directory.IsPaired(b.Id) && b.Network.Directory.IsPaired(a.Id), "Direct pairing with the same code failed");
        });
        await s.TestAsync("Unpaired certificates cannot open a session", async () =>
        {
            using var b = Node.Create("B"); using var stranger = DeviceIdentity.CreateEphemeral();
            var (client, ssl, _) = await PeerLink.ConnectAsync(b.Endpoint, stranger, _ => true, Timeout());
            using (client) using (ssl)
            {
                await Frame.WriteAsync(ssl, Frame.Empty(FrameType.Heartbeat), Timeout());
                await T.ThrowsAsync<IOException>(async () => { while (true) await Frame.ReadAsync(ssl, Timeout()); });
            }
            T.Check(!b.Network.IsConnected(stranger.Id), "Stranger linked");
        });
        await s.TestAsync("A dropped link reconnects; a silent peer is cut after the read timeout", async () =>
        {
            using var a = Node.Create("A"); using var b = Node.Create("B");
            await a.Network.PairAsync(b.Endpoint, b.Network.OpenPairing().Code, Timeout());
            await T.Eventually(() => b.Network.IsConnected(a.Id), "linked");
            var downs = 0; b.Network.LinkDown += _ => Interlocked.Increment(ref downs);
            a.Network.Links.Single().Close();
            await T.Eventually(() => downs == 1, "drop noticed");
            await T.Eventually(() => a.Network.IsConnected(b.Id) && b.Network.IsConnected(a.Id), "reconnected");
            a.Network.Dispose();
            await T.Eventually(() => downs == 2, "closed peer noticed");
            // Paired certificate, but it never sends another byte after the opening frame.
            var (client, ssl, _) = await PeerLink.ConnectAsync(b.Endpoint, a.Identity, id => id == b.Id, Timeout());
            using (client) using (ssl)
            {
                await Frame.WriteAsync(ssl, Frame.Empty(FrameType.Heartbeat), Timeout());
                await T.Eventually(() => b.Network.IsConnected(a.Id), "silent link accepted");
                var watch = System.Diagnostics.Stopwatch.StartNew();
                await T.Eventually(() => downs == 3, "silent peer cut", 6000);
                T.Check(watch.Elapsed < TimeSpan.FromSeconds(5), "Read timeout too slow");
            }
        });
        await s.TestAsync("A held-up link is reported with how long nothing came, and a failed link says why it closed", async () =>
        {
            using var a = Node.Create("A"); using var b = Node.Create("B");
            await a.Network.PairAsync(b.Endpoint, b.Network.OpenPairing().Code, Timeout());
            a.Network.Dispose();
            await T.Eventually(() => !b.Network.IsConnected(a.Id), "app link gone");
            List<string> troubles = []; b.Network.Trouble += (id, what) => { lock (troubles) troubles.Add(what); };
            string? reason = null; b.Network.LinkDown += link => reason = link.CloseReason;
            var (client, ssl, _) = await PeerLink.ConnectAsync(b.Endpoint, a.Identity, id => id == b.Id, Timeout());
            using (client) using (ssl)
            {
                await Frame.WriteAsync(ssl, Frame.Empty(FrameType.Heartbeat), Timeout());
                await T.Eventually(() => b.Network.IsConnected(a.Id), "linked");
                // Heartbeats come every 500 ms; 1.3 s of nothing is a stall, though not yet a dead link.
                await Task.Delay(1300);
                await Frame.WriteAsync(ssl, Frame.Empty(FrameType.Heartbeat), Timeout());
                await T.Eventually(() => { lock (troubles) return troubles.Any(t => t.Contains("veri gelmedi")); }, "stall reported");
                T.Check(b.Network.IsConnected(a.Id), "A stall shorter than the read timeout closed the link");
            }
            await T.Eventually(() => reason != null, "closed with a reason");
            // Closing the socket ends with a FIN or a reset, depending on what is still in flight; both mean the other side closed it.
            T.Check(reason!.StartsWith("karşı taraf bağlantıyı", StringComparison.Ordinal), "Close reason: " + reason);
            lock (troubles) T.Check(troubles.Contains(reason), "Failure not reported as trouble");
            // A peer that goes quiet (asleep, unplugged) is cut after the read timeout and says so.
            reason = null;
            (client, ssl, _) = await PeerLink.ConnectAsync(b.Endpoint, a.Identity, id => id == b.Id, Timeout());
            using (client) using (ssl)
            {
                await Frame.WriteAsync(ssl, Frame.Empty(FrameType.Heartbeat), Timeout());
                await T.Eventually(() => reason != null, "silent link closed", 6000);
                T.Equal($"{PeerLink.ReadTimeout.TotalSeconds:0} sn veri gelmedi", reason, "Timeout reason");
            }
        });
        await s.TestAsync("Simultaneous reconnects settle on one link in the same direction on both sides", async () =>
        {
            using var a = Node.Create("A"); using var b = Node.Create("B");
            await a.Network.PairAsync(b.Endpoint, b.Network.OpenPairing().Code, Timeout());
            b.Network.Directory.AddOrUpdate(a.Id, address: a.Endpoint.ToString());
            for (var round = 0; round < 3; round++)
            {
                foreach (var l in a.Network.Links.Concat(b.Network.Links)) l.Close();
                await Task.Delay(1500);
                await T.Eventually(() => a.Network.Links.Count == 1 && b.Network.Links.Count == 1 && !a.Network.Links[0].IsClosed && !b.Network.Links[0].IsClosed
                    && a.Network.Links[0].Initiator != b.Network.Links[0].Initiator, "single consistent link");
            }
        });
        await s.TestAsync("Controllers exchange monitors and converge on one layout", async () =>
        {
            using var pair = await ControllerPair.Create();
            await T.Eventually(() => pair.A.Controller.Snapshot().Peers.Single().Device?.Monitors.Length == 1
                && pair.B.Controller.Snapshot().Peers.Single().Device?.Monitors.Length == 3, "monitors exchanged");
            await T.Eventually(() => pair.A.Controller.Snapshot().Layout.SameArrangement(pair.B.Controller.Snapshot().Layout), "same layout");
            pair.Arrange();
            await T.Eventually(() => pair.B.Controller.Snapshot().Layout.OffsetOf(pair.B.Id) - pair.B.Controller.Snapshot().Layout.OffsetOf(pair.A.Id)
                == Fixtures.RemoteAboveMiddle, "edited layout reached the peer");
            await T.Eventually(() => pair.A.Store.Load<ScreenLayout?>(ShareController.LayoutFile, () => null)?.Revision >= 1, "layout saved");
        });
        await s.TestAsync("The pointer crosses to the peer, types there, and the peer's own mouse takes it back", async () =>
        {
            using var pair = await ControllerPair.Create();
            pair.Arrange();
            await T.Eventually(() => pair.B.Controller.Snapshot().Layout.SameArrangement(pair.A.Controller.Snapshot().Layout), "layout synced");
            var a = pair.A.Controller; var anchor = new PointI(1280, 720);
            T.Equal(HookResult.Block, a.OnMouseMove(new(1000, -6), new(1000, 0), false), "Crossing");
            await T.Eventually(() => pair.B.Platform.Injected.Contains(new(EventKind.Move, 680, 1074)), "entered at matching point");
            T.Check(pair.A.Platform.Hidden.SequenceEqual([true]) && pair.A.Platform.Warps.SequenceEqual([anchor]), "Local pointer not parked");
            for (var i = 1; i <= 50; i++) a.OnMouseMove(anchor + new PointI(2, 0), anchor, false);
            a.OnKey(0xA2, 29, false, true, 0); a.OnKey(0x43, 46, false, true, 0);
            await T.Eventually(() => pair.B.Platform.Injected.Contains(new(EventKind.Key, 46, 1)), "keys arrived");
            T.Equal(new InputEvent(EventKind.Move, 780, 1074), pair.B.Platform.Injected.Last(e => e.Kind == EventKind.Move), "Final remote position");
            T.Check(pair.B.Controller.Snapshot().ControlledByName == "A" && a.Snapshot().ControllingName == "B", "Status names");
            T.Check(pair.A.Controller.IsBusy && pair.B.Controller.IsBusy, "Updates could restart mid-session");
            // Someone at DESKTOP grabs its own mouse.
            T.Equal(HookResult.Pass, pair.B.Controller.OnMouseMove(new(800, 1000), new(780, 1000), false), "Physical move on peer");
            await T.Eventually(() => a.Snapshot().ControllingName == null, "controller released");
            // Both sides apply pointer and key changes on their worker threads.
            T.Check(a.WaitForInput(TimeSpan.FromSeconds(2)) && pair.B.Controller.WaitForInput(TimeSpan.FromSeconds(2)), "Input worker stuck");
            T.Check(pair.A.Platform.Warps.Last() == new PointI(1000, 0) && pair.A.Platform.Hidden.Last() == false, "Not returned to the exit point");
            var released = pair.B.Platform.Injected.Where(e => e.Kind == EventKind.Key && e.B == 0).Select(e => e.A).ToHashSet();
            T.Check(released.SetEquals([29, 46]), "Held keys not released on the peer");
        });
        await s.TestAsync("A physical mouse event on the controlled machine never waits for an injection in progress", async () =>
        {
            using var pair = await ControllerPair.Create();
            pair.Arrange();
            await T.Eventually(() => pair.B.Controller.Snapshot().Layout.SameArrangement(pair.A.Controller.Snapshot().Layout), "layout synced");
            using var injecting = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
            // SendInput does not return until every low-level hook, including our own, has seen the event.
            pair.B.Platform.DuringInject = e => { if (e is { Kind: EventKind.Move, A: 700 }) { injecting.Set(); release.Wait(5000); } };
            var a = pair.A.Controller; var anchor = new PointI(1280, 720);
            a.OnMouseMove(new(1000, -6), new(1000, 0), false);
            a.OnMouseMove(anchor + new PointI(20, 0), anchor, false);
            T.Check(await Task.Run(() => injecting.Wait(5000)), "DESKTOP never injected the move");
            // Meanwhile DESKTOP's hook thread sees a 1-pixel physical move.
            var hook = Task.Run(() => pair.B.Controller.OnMouseMove(new(701, 1074), new(700, 1074), false));
            var returned = hook.Wait(1000);
            release.Set();
            T.Check(returned, "The hook waited for SendInput, which waits for the hook: Windows would time it out and drop the hook");
            T.Check(pair.B.Controller.Snapshot().ControlledByName != null, "A 1-pixel nudge took control back");
        });
        await s.TestAsync("Game mode: a paused machine sends the pointer back, refuses control and injects nothing until it resumes", async () =>
        {
            using var pair = await ControllerPair.Create();
            pair.Arrange();
            await T.Eventually(() => pair.B.Controller.Snapshot().Layout.SameArrangement(pair.A.Controller.Snapshot().Layout), "layout synced");
            var a = pair.A.Controller; var b = pair.B.Controller;
            a.OnMouseMove(new(1000, -6), new(1000, 0), false);
            a.OnKey(0xA0, 42, false, true, 0); // Shift held on DESKTOP when its game starts
            await T.Eventually(() => pair.B.Platform.Injected.Contains(new(EventKind.Key, 42, 1)), "session running");
            b.SetPaused(true);
            await T.Eventually(() => a.Snapshot().ControllingName == null, "pointer sent home");
            await T.Eventually(() => a.Snapshot().Peers.Single().Paused, "controller sees the pause");
            T.Check(b.WaitForInput(TimeSpan.FromSeconds(2)) && pair.B.Platform.Injected.Contains(new(EventKind.Key, 42, 0)), "Held key not released");
            var injectedBefore = pair.B.Platform.Injected.Length;
            T.Equal(HookResult.Pass, a.OnMouseMove(new(1000, -7), new(1000, 0), false), "Switched into a paused machine");
            // An older peer that ignores the flag still gets nowhere.
            pair.A.Network.Send(pair.B.Id, Frame.Enter(new(500, 500)));
            pair.A.Network.Send(pair.B.Id, Frame.Input(new(EventKind.Key, 30, 1)));
            await Task.Delay(300);
            T.Check(b.WaitForInput(TimeSpan.FromSeconds(2)) && pair.B.Platform.Injected.Length == injectedBefore, "Input injected while paused");
            T.Check(b.Snapshot() is { Paused: true, ControlledByName: null }, "Paused machine accepted control");
            b.SetPaused(false);
            await T.Eventually(() => !a.Snapshot().Peers.Single().Paused, "resume announced");
            T.Equal(HookResult.Block, a.OnMouseMove(new(1000, -8), new(1000, 0), false), "Switching after the game closed");
        });
        await s.TestAsync("Game lock here: no edge or hotkey switch while a game is in front, both work after Alt+Tab", async () =>
        {
            var envA = new FakeEnvironment { GameFront = true };
            using var pair = await ControllerPair.Create(environmentA: envA);
            pair.Arrange();
            await T.Eventually(() => pair.B.Controller.Snapshot().Layout.SameArrangement(pair.A.Controller.Snapshot().Layout), "layout synced");
            var a = pair.A.Controller;
            List<string> notices = [];
            a.Notice += n => { lock (notices) notices.Add(n); };
            a.UpdateOptions(o => o with { NextDeviceHotkey = new(KeyMods.Ctrl | KeyMods.Shift, 0x4E), JumpMods = KeyMods.Ctrl | KeyMods.Alt });
            T.Equal(HookResult.Pass, a.OnMouseMove(new(1000, -6), new(1000, 0), false), "Crossed out of a game");
            // Windows' key state decides the modifiers while the pointer is here.
            envA.Down.UnionWith([0xA2, 0xA0]);
            a.OnKey(0xA2, 29, false, true, 0); a.OnKey(0xA0, 42, false, true, 0);
            T.Equal(HookResult.Block, a.OnKey(0x4E, 49, false, true, 0), "Ctrl+Shift+N");
            a.OnKey(0x4E, 49, false, false, 0); a.OnKey(0xA0, 42, false, false, 0);
            envA.Down.Remove(0xA0); envA.Down.Add(0xA4);
            a.OnKey(0xA4, 56, false, true, 0);
            T.Equal(HookResult.Block, a.OnKey(0x31, 2, false, true, 0), "Ctrl+Alt+1");
            a.OnKey(0x31, 2, false, false, 0); a.OnKey(0xA4, 56, false, false, 0);
            envA.Down.Remove(0xA4); envA.Down.Add(0xA0);
            T.Check(a.Snapshot().ControllingName == null && pair.B.Controller.Snapshot().ControlledByName == null, "Left a game in front");
            lock (notices) T.Check(notices.Count == 3 && notices.All(n => n == "Oyun öndeyken geçiş kilitli · Alt+Tab ile oyundan çıkınca geçebilirsiniz."),
                "Notices: " + string.Join(" | ", notices));
            envA.GameFront = false; // Alt+Tab
            a.OnKey(0xA0, 42, false, true, 0);
            T.Equal(HookResult.Block, a.OnKey(0x4E, 49, false, true, 0), "Ctrl+Shift+N after Alt+Tab");
            await T.Eventually(() => pair.B.Controller.Snapshot().ControlledByName != null, "jumped after Alt+Tab");
        });
        await s.TestAsync("A peer's input never reaches a locked game: a click on it, or the game coming in front, sends the pointer back", async () =>
        {
            var envB = new FakeEnvironment();
            using var pair = await ControllerPair.Create(environmentB: envB);
            pair.Arrange();
            await T.Eventually(() => pair.B.Controller.Snapshot().Layout.SameArrangement(pair.A.Controller.Snapshot().Layout), "layout synced");
            var a = pair.A.Controller; var b = pair.B.Controller; var anchor = new PointI(1280, 720);
            List<string> notices = [];
            b.Notice += n => { lock (notices) notices.Add(n); };
            a.OnMouseMove(new(1000, -6), new(1000, 0), false);
            a.OnKey(0xA0, 42, false, true, 0); // Shift held
            await T.Eventually(() => pair.B.Platform.Injected.Contains(new(EventKind.Key, 42, 1)), "session running");
            // The game's window is behind, under the pointer: moving over it is fine, clicking it is not.
            envB.GameBelow = true;
            a.OnMouseMove(anchor + new PointI(5, 0), anchor, false);
            await T.Eventually(() => pair.B.Platform.Injected.Contains(new(EventKind.Move, 685, 1074)), "moved over the game window");
            a.OnMouseWheel(120, false);
            a.OnMouseMove(anchor + new PointI(1, 0), anchor, false);
            await T.Eventually(() => pair.B.Platform.Injected.Contains(new(EventKind.Move, 686, 1074)), "a wheel turn over the game sent the pointer back");
            T.Check(b.Snapshot().ControlledByName != null && !pair.B.Platform.Injected.Any(e => e.Kind == EventKind.Wheel), "The wheel turn reached the game");
            a.OnMouseButton(1, true);
            await T.Eventually(() => a.Snapshot().ControllingName == null, "pointer sent back after the click");
            T.Check(b.WaitForInput(TimeSpan.FromSeconds(2)), "Input worker stuck");
            T.Check(!pair.B.Platform.Injected.Any(e => e.Kind == EventKind.Button), "The click reached the game");
            T.Check(pair.B.Platform.Injected.Contains(new(EventKind.Key, 42, 0)), "Held Shift not released");
            lock (notices) T.Check(notices.Any(n => n.Contains("oyuna tıklayamaz")), "Notices: " + string.Join(" | ", notices));
            a.OnMouseButton(1, false); a.OnKey(0xA0, 42, false, false, 0);

            // Back in; then the game comes to the front over there.
            envB.GameBelow = false;
            T.Check(a.WaitForInput(TimeSpan.FromSeconds(2)), "Return home still queued");
            a.OnMouseMove(new(1000, -7), new(1000, 0), false);
            await T.Eventually(() => b.Snapshot().ControlledByName != null, "entered again");
            T.Check(b.WaitForInput(TimeSpan.FromSeconds(2)), "Input worker stuck");
            var before = pair.B.Platform.Injected.Length;
            envB.GameFront = true;
            a.OnMouseMove(anchor + new PointI(3, 0), anchor, false);
            a.OnKey(0x57, 17, false, true, 0);
            await T.Eventually(() => a.Snapshot().ControllingName == null, "pointer sent back when the game came in front");
            T.Check(b.WaitForInput(TimeSpan.FromSeconds(2)), "Input worker stuck");
            var after = pair.B.Platform.Injected.Skip(before).ToList();
            T.Check(!after.Any(e => e.Kind == EventKind.Move || e is { Kind: EventKind.Key or EventKind.Button, B: 1 }), "Input reached the game: " + string.Join(", ", after));
        });
        await s.TestAsync("Losing the peer mid-session brings the pointer home", async () =>
        {
            using var pair = await ControllerPair.Create();
            pair.Arrange();
            await T.Eventually(() => pair.B.Controller.Snapshot().Layout.SameArrangement(pair.A.Controller.Snapshot().Layout), "layout synced");
            pair.A.Controller.OnMouseMove(new(1000, -6), new(1000, 0), false);
            await T.Eventually(() => pair.B.Controller.Snapshot().ControlledByName != null, "entered");
            pair.B.Network.Dispose();
            await T.Eventually(() => pair.A.Controller.Snapshot().ControllingName == null, "returned home");
            T.Check(pair.A.Controller.WaitForInput(TimeSpan.FromSeconds(2)), "Input worker stuck");
            T.Check(pair.A.Platform.Warps.Last() == new PointI(1000, 0) && pair.A.Platform.Hidden.Last() == false, "Pointer stranded");
            T.Equal(HookResult.Pass, pair.A.Controller.OnMouseMove(new(1000, -6), new(1000, 0), false), "Offline peer still a target");
        });
        await s.TestAsync("Jump hotkeys follow the layout letters, and the peer releases a held Alt without opening a menu", async () =>
        {
            using var pair = await ControllerPair.Create();
            pair.Arrange();
            await T.Eventually(() => pair.B.Controller.Snapshot().Layout.SameArrangement(pair.A.Controller.Snapshot().Layout), "layout synced");
            var a = pair.A.Controller;
            a.UpdateOptions(o => o with { JumpMods = KeyMods.Ctrl | KeyMods.Alt });
            a.OnKey(0xA2, 29, false, true, 0); a.OnKey(0xA4, 56, false, true, 0);
            T.Equal(HookResult.Block, a.OnKey(0x31, 2, false, true, 0), "Ctrl+Alt+1");
            await T.Eventually(() => pair.B.Platform.Injected.Contains(new(EventKind.Move, 960, 540)), "jumped to the centre of A (DESKTOP)");
            T.Check(pair.A.Platform.Masks == 1, "Releasing the local Alt would open a menu");
            T.Equal(HookResult.Block, a.OnKey(0x31, 2, false, false, 0), "Hotkey release must stay swallowed");
            T.Equal(HookResult.Pass, a.OnKey(0xA4, 56, false, false, 0), "Alt pressed here is released here");
            T.Equal(HookResult.Pass, a.OnKey(0xA2, 29, false, false, 0), "Ctrl pressed here is released here");
            // Pressed while DESKTOP has the pointer, so they go there; 3 = C, the middle monitor.
            a.OnKey(0xA2, 29, false, true, 0); a.OnKey(0xA4, 56, false, true, 0);
            await T.Eventually(() => pair.B.Platform.Injected.Contains(new(EventKind.Key, 56, 1)), "Alt reached DESKTOP");
            T.Equal(HookResult.Block, a.OnKey(0x33, 4, false, true, 0), "Ctrl+Alt+3");
            await T.Eventually(() => a.Snapshot().ControllingName == null && pair.B.Controller.Snapshot().ControlledByName == null, "came home");
            T.Check(a.WaitForInput(TimeSpan.FromSeconds(2)) && pair.B.Controller.WaitForInput(TimeSpan.FromSeconds(2)), "Input worker stuck");
            T.Equal(new PointI(1280, 720), pair.A.Platform.Warps.Last(), "Centre of monitor C");
            var injected = pair.B.Platform.Injected.ToList();
            int mask = injected.IndexOf(new(EventKind.Heartbeat, 0xE8)), altUp = injected.IndexOf(new(EventKind.Key, 56, 0));
            T.Check(mask >= 0 && mask < altUp, $"Mask {mask} must come before the Alt release {altUp}");
            T.Check(!pair.B.Platform.Injected.Any(e => e.Kind == EventKind.Key && e.A is 2 or 4), "Digit leaked to DESKTOP");
        });
        await s.TestAsync("The toggle hotkey and blocked pushes report a notice, and options are saved", async () =>
        {
            using var pair = await ControllerPair.Create();
            pair.Arrange();
            await T.Eventually(() => pair.B.Controller.Snapshot().Layout.SameArrangement(pair.A.Controller.Snapshot().Layout), "layout synced");
            var a = pair.A.Controller;
            List<string> notices = [];
            a.Notice += n => { lock (notices) notices.Add(n); };
            a.UpdateOptions(o => o with { RequiredKey = SwitchKey.Shift, ToggleHotkey = new(KeyMods.Ctrl | KeyMods.Shift, 0x53) });
            T.Equal(HookResult.Pass, a.OnMouseMove(new(1000, -6), new(1000, 0), false), "Crossed without Shift");
            lock (notices) T.Check(notices.SequenceEqual(["Geçmek için Shift tuşunu basılı tutun."]), "Notices: " + string.Join(" | ", notices));
            a.OnKey(0xA2, 29, false, true, 0); a.OnKey(0xA0, 42, false, true, 0);
            T.Equal(HookResult.Block, a.OnKey(0x53, 31, false, true, 0), "Ctrl+Shift+S");
            T.Check(!a.Options.SwitchingEnabled, "Toggle did not switch edge switching off");
            lock (notices) T.Check(notices.Last() == "Kenardan geçiş kapatıldı.", "Notices: " + string.Join(" | ", notices));
            await T.Eventually(() => pair.A.Store.Load<SwitchOptions?>(ShareController.PreferencesFile, () => null) is { SwitchingEnabled: false, RequiredKey: SwitchKey.Shift },
                "options saved in the background");
            lock (notices) T.Check(!notices.Any(n => n.Contains("kaydedilemedi")), "Save failed: " + string.Join(" | ", notices));
            T.Equal(HookResult.Pass, a.OnMouseMove(new(1000, -7), new(1000, 0), false), "Crossed while switching is off");
        });
        return s.Count;
    }

    internal static CancellationToken Timeout() => new CancellationTokenSource(TimeSpan.FromSeconds(15)).Token;

    internal sealed class Node : IDisposable
    {
        public required string Name { get; init; }
        public required DeviceIdentity Identity { get; init; }
        public required PeerNetwork Network { get; init; }
        public required SettingsStore Store { get; init; }
        public string Id => Identity.Id;
        public IPEndPoint Endpoint => new(IPAddress.Loopback, Network.Port);
        public FakePlatform Platform { get; } = new();
        public ShareController Controller { get; private set; } = null!;
        private bool disposed;

        public static Node Create(string name)
        {
            var identity = DeviceIdentity.CreateEphemeral();
            var store = new SettingsStore(Path.Combine(Path.GetTempPath(), "banko-share-tests", Guid.NewGuid().ToString("N")));
            var network = new PeerNetwork(identity, name, new PeerDirectory(store), port: 0, discovery: false);
            network.Start();
            return new Node { Name = name, Identity = identity, Network = network, Store = store };
        }

        public Node WithController(MonitorInfo[] monitors, ISwitchEnvironment? environment = null, string version = "test")
        {
            Controller = new ShareController(new DeviceInfo(Id, Name, monitors), Network, Platform, Store, version, environment);
            return this;
        }

        public void Dispose()
        {
            if (disposed) return; disposed = true;
            Controller?.Dispose(); Network.Dispose(); Network.Directory.Flush(TimeSpan.FromSeconds(2)); Identity.Dispose();
            try { Directory.Delete(Store.DirectoryPath, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>A = BANKOARTS (three monitors), B = DESKTOP (one monitor). Created before pairing so Hello carries monitors.</summary>
    internal sealed class ControllerPair : IDisposable
    {
        public required Node A { get; init; }
        public required Node B { get; init; }

        public static async Task<ControllerPair> Create(ISwitchEnvironment? environmentA = null, ISwitchEnvironment? environmentB = null)
        {
            var a = Node.Create("A").WithController(Fixtures.Bankoarts, environmentA);
            var b = Node.Create("B").WithController(Fixtures.Desktop, environmentB);
            await a.Network.PairAsync(b.Endpoint, b.Network.OpenPairing().Code, Timeout());
            // PeerVersion is set together with the switch engine's peer entry; the device alone can come from the saved list first.
            await T.Eventually(() => a.Controller.PeerVersion(b.Id) != null && b.Controller.PeerVersion(a.Id) != null
                && a.Controller.Snapshot().Peers.Any(p => p.Connected && p.Device != null)
                && b.Controller.Snapshot().Peers.Any(p => p.Connected && p.Device != null), "controllers see each other");
            return new ControllerPair { A = a, B = b };
        }

        /// <summary>Drags DESKTOP to sit above BANKOARTS' middle monitor, as on the real desk.</summary>
        public void Arrange()
        {
            var origin = A.Controller.Snapshot().Layout.OffsetOf(A.Id);
            T.Check(A.Controller.MoveDevice(B.Id, origin + Fixtures.RemoteAboveMiddle, 40), "Layout edit refused");
        }

        public void Dispose() { A.Dispose(); B.Dispose(); }
    }
}
