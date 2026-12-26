// The engine `messagemode`/`messagemode2`/`commandmode` chat prompt — anchored directly below the bottom-left
// ChatPanel (matching Xonotic / DarkPlaces Con_DrawNotifyRect) with full line editing (movable caret, word
// navigation, Delete, Ctrl+W/Ctrl+Backspace/Ctrl+U/Ctrl+K, Up/Down message history, Tab player-name completion,
// horizontal scroll, and Xonotic color-code preview).
using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Engine.Console;
using VortexArena.Game.Text;

namespace VortexArena.Game.Hud;

/// <summary>
/// The messagemode chat input line. Owned by the Shell (lives across matches); opened by <c>messagemode</c>
/// (T/Enter), <c>messagemode2</c> (Y), or <c>commandmode</c> (scoreboard Ctrl+T). Anchors directly beneath the
/// active <see cref="ChatPanel"/> via <see cref="AnchorProvider"/> so chat input and chat history sit together
/// in the bottom-left HUD area like Xonotic.
/// </summary>
public partial class ChatPrompt : Control
{
    /// <summary>True while the prompt is open (DP <c>key_dest == key_message</c>: movement/fire suppressed,
    /// <c>PHYS_INPUT_BUTTON_CHAT</c> raised).</summary>
    public static volatile bool IsOpen;

    /// <summary>Host-wired sink for the submitted command line ("say hello" / "say_team hello").</summary>
    public Action<string>? Submit { get; set; }

    /// <summary>Returns the screen-space anchor rectangle directly below the active <see cref="ChatPanel"/>.</summary>
    public Func<Vector2, Rect2>? AnchorProvider { get; set; }

    /// <summary>Returns live player display names for Tab completion.</summary>
    public Func<IReadOnlyList<string>>? PlayerNamesProvider { get; set; }

    private readonly ChatLineEditor _editor = new(ChatLineEditor.DefaultMaxLength);
    private bool _team;
    private bool _commandMode;
    private float _caretPhase;

    public override void _Ready()
    {
        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        Visible = false;
        ProcessMode = ProcessModeEnum.Always;
        SetProcess(false);
    }

    /// <summary>Open the prompt (QC/DP <c>messagemode</c> = public, <c>messagemode2</c> = team chat).</summary>
    public void Open(bool team) => Open(team, commandMode: false, prefill: "");

    /// <summary>Open the prompt for public chat, team chat, or raw <c>commandmode</c> with optional prefill.</summary>
    public void Open(bool team, bool commandMode, string prefill)
    {
        _team = team;
        _commandMode = commandMode;
        _editor.Reset(prefill);
        _caretPhase = 0f;
        Visible = true;
        if (GetParent() is CanvasLayer chatLayer)
            VortexArena.Game.Client.CanvasLayerDetach.SetActive(chatLayer, true);
        IsOpen = true;
        SetProcess(true);
        QueueRedraw();
    }

    public void Close()
    {
        Visible = false;
        if (GetParent() is CanvasLayer chatLayer)
            VortexArena.Game.Client.CanvasLayerDetach.SetActive(chatLayer, false);
        IsOpen = false;
        _commandMode = false;
        _editor.Reset("");
        SetProcess(false);
    }

    public override void _Process(double delta)
    {
        if (!Visible) return;
        using var _prof = VortexArena.Game.Client.FrameProfiler.Scope("chat");
        _caretPhase += (float)delta;
        QueueRedraw();
    }

    public override void _Input(InputEvent @event)
    {
        if (!Visible || @event is not InputEventKey key || !key.Pressed)
            return;

        if (VortexArena.Game.Console.ConsoleState.IsOpen)
            return;

        // Escape cancels via Shell._UnhandledKeyInput release edge; backtick opens console over chat.
        if (key.Keycode is Key.Escape or Key.Quoteleft)
            return;

        GetViewport().SetInputAsHandled();
        _caretPhase = 0f;

        switch (key.Keycode)
        {
            case Key.Enter:
            case Key.KpEnter:
                if (key.Echo)
                    return;
                string text = _editor.Text.Trim();
                if (text.Length > 0)
                {
                    _editor.CommitHistory(text);
                    Submit?.Invoke(_commandMode ? text : (_team ? "say_team " : "say ") + text);
                }
                Close();
                return;

            case Key.Backspace:
                if (key.CtrlPressed) _editor.DeleteWordBack();
                else _editor.Backspace();
                QueueRedraw();
                return;

            case Key.Delete:
                _editor.Delete();
                QueueRedraw();
                return;

            case Key.Left:
                _editor.MoveLeft(key.CtrlPressed);
                QueueRedraw();
                return;

            case Key.Right:
                _editor.MoveRight(key.CtrlPressed);
                QueueRedraw();
                return;

            case Key.Home:
                _editor.Home();
                QueueRedraw();
                return;

            case Key.End:
                _editor.End();
                QueueRedraw();
                return;

            case Key.Up:
                _editor.HistoryPrev();
                QueueRedraw();
                return;

            case Key.Down:
                _editor.HistoryNext();
                QueueRedraw();
                return;

            case Key.Tab:
                _editor.TabComplete(PlayerNamesProvider?.Invoke());
                QueueRedraw();
                return;

            case Key.W when key.CtrlPressed:
                _editor.DeleteWordBack();
                QueueRedraw();
                return;

            case Key.U when key.CtrlPressed:
                _editor.ClearToStart();
                QueueRedraw();
                return;

            case Key.K when key.CtrlPressed:
                _editor.ClearToEnd();
                QueueRedraw();
                return;

            case Key.V when key.CtrlPressed:
                _editor.Insert(DisplayServer.ClipboardGet());
                QueueRedraw();
                return;

            case Key.C when key.CtrlPressed:
                if (_editor.Text.Length > 0)
                    DisplayServer.ClipboardSet(_editor.Text);
                return;
        }

        if (key.CtrlPressed || key.AltPressed)
            return;

        if (key.Unicode >= 32 && key.Unicode <= 0x10FFFF
            && !(key.Unicode >= 0xD800 && key.Unicode <= 0xDFFF))
        {
            _editor.Insert(char.ConvertFromUtf32((int)key.Unicode));
            QueueRedraw();
        }
    }

    public override void _Draw()
    {
        if (!Visible) return;

        Vector2 viewport = GetViewportRect().Size;
        if (viewport.X <= 0f || viewport.Y <= 0f)
            return;

        float chatSize = VortexArena.Game.Menu.MenuState.Cvars.GetFloat("con_chatsize");
        if (!(chatSize > 0f)) chatSize = ChatPanel.DefaultChatSize;
        int fs = Mathf.Clamp(Mathf.RoundToInt(chatSize * DpText.PixelsPerUnit), 8, 64);

        Rect2 box = AnchorProvider?.Invoke(viewport) ?? ChatPanel.ComputeFallbackPromptRect(viewport);
        box.Size = new Vector2(box.Size.X, Mathf.Max(box.Size.Y, fs + 10f));
        if (box.End.Y > viewport.Y - 4f)
            box.Position = new Vector2(box.Position.X, Mathf.Max(4f, viewport.Y - box.Size.Y - 4f));

        Color accent = _commandMode
            ? new Color(1f, 0.78f, 0.28f, 0.95f)
            : _team
                ? new Color(0.28f, 0.92f, 0.48f, 0.95f)
                : new Color(0.26f, 0.74f, 1f, 0.95f);

        Color promptColor = _commandMode
            ? new Color(1f, 0.90f, 0.55f)
            : _team
                ? new Color(0.55f, 1f, 0.62f)
                : new Color(0.76f, 0.92f, 1f);

        // Sleek dark backdrop + left mode stripe right under the chat history box.
        DrawRect(box, new Color(0.03f, 0.06f, 0.11f, 0.78f));
        DrawRect(new Rect2(box.Position, new Vector2(3f, box.Size.Y)), accent);
        DrawRect(box.Grow(-0.5f), new Color(accent.R, accent.G, accent.B, 0.42f), false, 1f);

        string prompt = _commandMode ? "] " : _team ? "say_team: " : "say: ";
        float padX = 9f;
        float textY = Mathf.Round(box.Position.Y + (box.Size.Y - fs) * 0.5f);
        float promptW = DpText.Measure(DpText.Chat, prompt, fs);

        DpText.Draw(this, DpText.Chat, new Vector2(box.Position.X + padX, textY), prompt, fs, promptColor);

        float fieldX = box.Position.X + padX + promptW;
        float fieldW = Mathf.Max(24f, box.End.X - fieldX - 10f);

        string full = _editor.Text;
        int caret = Math.Clamp(_editor.Caret, 0, full.Length);

        if (_commandMode)
        {
            DrawPlainInput(full, caret, fieldX, textY, fieldW, fs, box.End.X, accent);
            return;
        }

        // Live Xonotic color-code preview: active tags tint the text in place while any tag the caret
        // is inside or touching reveals its raw syntax (e.g. "^1", "^x0f8") so it stays effortless to edit.
        List<ChatInputSegment> segments = ChatFormatting.BuildPromptPreview(full, caret, out int displayCaret);
        var displaySb = new System.Text.StringBuilder(full.Length);
        for (int i = 0; i < segments.Count; i++)
            displaySb.Append(segments[i].Text);
        string displayPlain = displaySb.ToString();
        displayCaret = Math.Clamp(displayCaret, 0, displayPlain.Length);

        // Compute horizontal windowing so the caret always stays visible even on long lines.
        int viewStart = 0;
        float caretOffsetPx = DpText.Measure(DpText.Chat, displayPlain.Substring(0, displayCaret), fs);
        if (caretOffsetPx > fieldW - 6f)
        {
            while (viewStart < displayCaret && DpText.Measure(DpText.Chat, displayPlain.Substring(viewStart, displayCaret - viewStart), fs) > fieldW - 10f)
                viewStart++;
        }

        int viewEnd = displayPlain.Length;
        while (viewEnd > viewStart && DpText.Measure(DpText.Chat, displayPlain.Substring(viewStart, viewEnd - viewStart), fs) > fieldW)
            viewEnd--;

        int segStart = 0;
        for (int i = 0; i < segments.Count; i++)
        {
            ChatInputSegment seg = segments[i];
            int segEnd = segStart + seg.Text.Length;
            int visFrom = Math.Max(segStart, viewStart);
            int visTo = Math.Min(segEnd, viewEnd);
            if (visTo > visFrom)
            {
                string piece = seg.Text.Substring(visFrom - segStart, visTo - visFrom);
                float segX = fieldX + DpText.Measure(DpText.Chat, displayPlain.Substring(viewStart, visFrom - viewStart), fs);
                Color col;
                if (seg.IsRevealedTag)
                {
                    Color resolved = HudText.ResolveColorTag(seg.Text, new Color(0.76f, 0.88f, 1f));
                    col = new Color(
                        Mathf.Lerp(0.64f, resolved.R, 0.45f),
                        Mathf.Lerp(0.76f, resolved.G, 0.45f),
                        Mathf.Lerp(0.90f, resolved.B, 0.45f),
                        0.92f);
                    float pieceW = DpText.Measure(DpText.Chat, piece, fs);
                    DrawRect(new Rect2(Mathf.Round(segX) - 1f, textY - 1f, pieceW + 2f, fs + 2f),
                        new Color(col.R, col.G, col.B, 0.16f));
                }
                else
                {
                    col = HudText.ResolveColorTag(seg.ColorTag, Colors.White);
                }
                DpText.Draw(this, DpText.Chat, new Vector2(segX, textY), piece, fs, col);
            }
            segStart = segEnd;
        }

        DrawCaret(displayPlain, viewStart, displayCaret, fieldX, textY, fs, box.End.X, accent);
    }

    private void DrawPlainInput(string full, int caret, float fieldX, float textY, float fieldW, int fs, float boxRight, Color accent)
    {
        int viewStart = 0;
        float caretOffsetPx = DpText.Measure(DpText.Chat, full.Substring(0, caret), fs);
        if (caretOffsetPx > fieldW - 6f)
        {
            while (viewStart < caret && DpText.Measure(DpText.Chat, full.Substring(viewStart, caret - viewStart), fs) > fieldW - 10f)
                viewStart++;
        }

        int viewEnd = full.Length;
        while (viewEnd > viewStart && DpText.Measure(DpText.Chat, full.Substring(viewStart, viewEnd - viewStart), fs) > fieldW)
            viewEnd--;

        string visibleSlice = full.Substring(viewStart, viewEnd - viewStart);
        if (visibleSlice.Length > 0)
            DpText.Draw(this, DpText.Chat, new Vector2(fieldX, textY), visibleSlice, fs, Colors.White);

        DrawCaret(full, viewStart, caret, fieldX, textY, fs, boxRight, accent);
    }

    private void DrawCaret(string displayPlain, int viewStart, int displayCaret, float fieldX, float textY, int fs, float boxRight, Color accent)
    {
        // Crisp blinking bar caret at exact pixel offset (solid immediately after any key press).
        bool showCaret = (int)(_caretPhase * 2.2f) % 2 == 0;
        if (!showCaret)
            return;

        float cx = fieldX + DpText.Measure(DpText.Chat, displayPlain.Substring(viewStart, Math.Max(0, displayCaret - viewStart)), fs);
        cx = Mathf.Clamp(cx, fieldX, boxRight - 6f);
        DrawRect(new Rect2(Mathf.Round(cx), textY - 1f, 2f, fs + 2f), accent);
    }
}
