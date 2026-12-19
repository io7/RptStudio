using System;
using System.Collections.Generic;

namespace RptStudio.VisualStudio;

// Broadcasts Visual Studio compatibility-mode changes across open report panes without
// duplicating listeners across dock/float reloads or retaining closed panes in a static event.
internal sealed class CompatibilityModeChannel
{
    private readonly List<Action<bool>> listeners = new();

    internal int Count => listeners.Count;

    internal void Attach(Action<bool> listener)
    {
        if (!listeners.Contains(listener)) listeners.Add(listener);
    }

    internal void Detach(Action<bool> listener) => listeners.Remove(listener);

    internal void Publish(bool extended)
    {
        foreach (var listener in listeners.ToArray()) listener(extended);
    }
}
