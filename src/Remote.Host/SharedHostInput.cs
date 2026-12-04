namespace Remote.Host;

internal sealed class SharedHostInput
{
    private readonly Dictionary<HostInput, int> owners = [];

    internal sealed class Session(SharedHostInput shared, Func<HostInput, bool> send)
    {
        private readonly HashSet<HostInput> held = [];

        internal void Input(ReadOnlySpan<HostInput> events)
        {
            lock (shared.owners)
                foreach (var e in events)
                {
                    if (e.Type is HostInput.ScanCode or HostInput.Unicode)
                    {
                        var key = e with { Flags = e.Type == HostInput.ScanCode ? e.Flags & 0x300 : 0, B = 0 };
                        Change(key, e, (e.Flags & 0x8000) == 0, true);
                    }
                    else if (e.Type is HostInput.Mouse or HostInput.ExtraMouse)
                    {
                        int mask = e.Type == HostInput.Mouse ? e.Flags & 0x7000 : e.Flags & 3;
                        if (mask == 0 || e.Type == HostInput.Mouse && (e.Flags & 0x600) != 0) { send(e); continue; }
                        bool moved = false, down = (e.Flags & 0x8000) != 0;
                        while (mask != 0)
                        {
                            int button = mask & -mask; mask -= button;
                            moved |= Change(new(e.Type, button, 0, 0), e with { Flags = button | (down ? 0x8000 : 0) }, down, false);
                        }
                        if (!moved) send(new(HostInput.Mouse, 0x800, e.A, e.B));
                    }
                }
        }

        private bool Change(HostInput key, HostInput e, bool down, bool repeat)
        {
            int count = shared.owners.GetValueOrDefault(key);
            if (down)
            {
                if (held.Contains(key)) return repeat && send(e);
                if (count == 0 && !send(e)) return false;
                held.Add(key); shared.owners[key] = count + 1;
                return count == 0;
            }
            if (!held.Contains(key) || (count == 1 && !send(e))) return false;
            held.Remove(key);
            if (count == 1) shared.owners.Remove(key); else shared.owners[key] = count - 1;
            return count == 1;
        }

        internal void Release(bool canSend)
        {
            lock (shared.owners)
            {
                foreach (var key in held)
                {
                    int remaining = shared.owners[key] - 1;
                    if (remaining != 0) { shared.owners[key] = remaining; continue; }
                    shared.owners.Remove(key);
                    if (canSend) send(key.Type is HostInput.Mouse or HostInput.ExtraMouse
                        ? key with { A = -1, B = -1 } : key with { Flags = key.Flags | 0x8000 });
                }
                held.Clear();
            }
        }
    }
}
