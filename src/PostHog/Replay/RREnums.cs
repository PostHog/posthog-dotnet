namespace PostHog.Replay;

// Ported from posthog-android's com.posthog.internal.replay (rrweb event model). Values are the rrweb wire values.

/// <summary>The rrweb event type.</summary>
internal enum RREventType
{
    /// <summary>DOM content loaded.</summary>
    DomContentLoaded = 0,
    /// <summary>Load.</summary>
    Load = 1,
    /// <summary>A full snapshot of the screen.</summary>
    FullSnapshot = 2,
    /// <summary>A change since the last snapshot.</summary>
    IncrementalSnapshot = 3,
    /// <summary>Recording metadata: screen size and href.</summary>
    Meta = 4,
    /// <summary>A custom event.</summary>
    Custom = 5,
    /// <summary>A plugin event.</summary>
    Plugin = 6,
}

/// <summary>The source of an incremental snapshot.</summary>
internal enum RRIncrementalSource
{
    /// <summary>Wireframes added, removed or updated.</summary>
    Mutation = 0,
    /// <summary>Mouse move.</summary>
    MouseMove = 1,
    /// <summary>Mouse or touch interaction.</summary>
    MouseInteraction = 2,
    /// <summary>Scroll.</summary>
    Scroll = 3,
    /// <summary>Viewport resize.</summary>
    ViewportResize = 4,
    /// <summary>Input.</summary>
    Input = 5,
    /// <summary>Touch move.</summary>
    TouchMove = 6,
    /// <summary>Media interaction.</summary>
    MediaInteraction = 7,
    /// <summary>Style sheet rule.</summary>
    StyleSheetRule = 8,
    /// <summary>Canvas mutation.</summary>
    CanvasMutation = 9,
    /// <summary>Font.</summary>
    Font = 10,
    /// <summary>Log.</summary>
    Log = 11,
    /// <summary>Drag.</summary>
    Drag = 12,
    /// <summary>Style declaration.</summary>
    StyleDeclaration = 13,
    /// <summary>Selection.</summary>
    Selection = 14,
    /// <summary>Adopted style sheet.</summary>
    AdoptedStyleSheet = 15,
    /// <summary>Custom element.</summary>
    CustomElement = 16,
}

/// <summary>The kind of mouse or touch interaction.</summary>
internal enum RRMouseInteraction
{
    /// <summary>Mouse up.</summary>
    MouseUp = 0,
    /// <summary>Mouse down.</summary>
    MouseDown = 1,
    /// <summary>Click.</summary>
    Click = 2,
    /// <summary>Context menu.</summary>
    ContextMenu = 3,
    /// <summary>Double click.</summary>
    DblClick = 4,
    /// <summary>Focus.</summary>
    Focus = 5,
    /// <summary>Blur.</summary>
    Blur = 6,
    /// <summary>Touch start (pointer down).</summary>
    TouchStart = 7,
    /// <summary>Touch move departed.</summary>
    TouchMoveDeparted = 8,
    /// <summary>Touch end (pointer up).</summary>
    TouchEnd = 9,
    /// <summary>Touch cancel.</summary>
    TouchCancel = 10,
}
