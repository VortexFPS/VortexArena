using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>What the mouse does to decorations in the 3D view.</summary>
public enum DecorEditTool
{
    Select,
    Add,
    Erase,
    Paint,
}

/// <summary>A point on the map that decorations can stand on.</summary>
public readonly record struct DecorSurfaceHit(Vector3 Position, Vector3 Normal);

/// <summary>Where the user points. The host sends the ray through the mouse, or through the crosshair.</summary>
/// <param name="Extend">Ctrl or Shift: add to the selection instead of replacing it.</param>
/// <param name="Duplicate">Alt: drag a copy and leave the original in place.</param>
public readonly record struct DecorPointer(Vector3 Origin, Vector3 Direction, bool Extend = false, bool Duplicate = false);

/// <summary>A dab of the paint tool.</summary>
public readonly record struct DecorPaintSpot(DecorSurfaceHit At, float Radius, DecorMaskBrushKind Mask);

/// <summary>A piece shown while it is moved or before it is added.</summary>
/// <param name="Blocked">It cannot stand here. Letting go puts it back.</param>
public readonly record struct DecorGhost(DecorSolvedPiece Piece, bool Blocked);

/// <summary>
/// Direct editing of decorations in the 3D view: select, move, turn, resize, add, erase and paint. The host sends pointer
/// input and draws what this class says. Every finished gesture is one undoable op, sent through <see cref="Commit"/>.
/// </summary>
public sealed class DecorEditSession
{
    public const float MinEraseRadius = 8, MaxEraseRadius = 256;
    public const float MinSpread = 24, MaxSpread = 256;
    private const int MostInAStroke = 160;
    private const float Reach = 8192;
    private const float DragAngle = .0035f;
    private const float AdjustPause = .35f;

    private readonly Func<Vector3, Vector3, float, DecorSurfaceHit?> _trace;
    private readonly DecorWorkspaceState _state;
    // How far beside a piece the pointer may be, as the tangent of the angle.
    private const float NearMiss = .006f;

    private readonly Random _random;
    private readonly List<string> _selection = [];
    private readonly List<DecorGhost> _ghosts = [];
    private readonly HashSet<string> _lifted = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _marked = new(StringComparer.OrdinalIgnoreCase);

    private VmapDocument? _doc;
    private DecorSolution? _shown;
    private InterpretedMap? _map;
    private DecorPieceBounds _bounds = new([]);
    private readonly List<DecorSolvedPiece> _near = [], _nearMovable = [];
    private int _lookedAt = -1;

    private Gesture _gesture;
    private DecorPointer _pressed, _pointer;
    private string? _pressedPiece;
    private bool _pressedSelected;
    private double _now, _adjustedAt;

    // Pieces being dragged or adjusted: where they were, and where they go.
    private readonly Dictionary<string, DecorPose> _from = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DecorPose> _to = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _blocked = new(StringComparer.OrdinalIgnoreCase);
    private Vector3 _grabOffset;
    private float _grabStandoff;
    private bool _copying;

    private DecorEditTool _tool;
    private string? _kit;
    private DecorPlacedPiece? _next;
    private readonly List<DecorPlacedPiece> _placed = [];
    private string? _eraseKit;
    private readonly List<(Vector3 Center, int? RoomId)> _stamps = [];
    private readonly List<DecorPaintSpot> _painted = [];
    private bool _generating;
    private DecorSurfaceHit? _brushAt;
    private float _eraseRadius = 40, _addTurn, _addScale = 1, _spread;
    private readonly List<Vector3> _taken = [];
    private DecorMaskBrushKind _mask = DecorMaskBrushKind.Wear;

    private bool _vary = true, _eraseSameKind;

    private enum Gesture
    {
        None,
        Click,
        Drag,
        Adjust,
        Place,
        Erase,
        Paint,
    }

    /// <param name="trace">The first map surface from a point along a direction, within a distance. Decorations are not surfaces.</param>
    /// <param name="random">What varies the shape, turn, size and spread of new pieces. Give a seeded one to get the same pieces every time.</param>
    public DecorEditSession(DecorWorkspaceState state, Func<Vector3, Vector3, float, DecorSurfaceHit?> trace, Random? random = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(trace);
        _state = state;
        _trace = trace;
        _random = random ?? new Random(); // capture-audit: map editor interactive brush-edit seed only
    }

    /// <summary>Finds map surfaces in <paramref name="index"/>, and never an entity that stands in the way.</summary>
    public static DecorSurfaceHit? Trace(VmapPickIndex index, Vector3 origin, Vector3 direction, float distance)
        => VmapPicking.Pick(index, origin, direction, VmapSelectionKind.Face, 0, distance, static _ => false) is { Hit: true } hit
            ? new(hit.Point, Vector3.Normalize(hit.Normal)) : null;

    /// <summary>Applies an op to the document. Returns false when it changed nothing.</summary>
    public Func<IVmapOp, bool>? Commit { get; set; }

    /// <summary>Goes up when anything that is drawn or shown in a panel changed.</summary>
    public int Revision { get; private set; }

    /// <summary>False while the decoration is still being generated.</summary>
    public bool CanEdit => _doc != null && _shown?.HandBase != null;

    // Painting only needs the walls, so it can go on while the style works in the last stroke.
    private bool CanUseTool => CanEdit || Tool == DecorEditTool.Paint && _generating && _doc != null;

    /// <summary>True between a press and its release, and while a size or turn is still being set.</summary>
    public bool IsBusy => _gesture != Gesture.None;

    public IReadOnlyList<string> Selection => _selection;
    public string? Hover { get; private set; }

    /// <summary>One short sentence on why something does not work here. Null when all is well.</summary>
    public string? Hint { get; private set; }

    public IReadOnlyList<DecorGhost> Ghosts => _ghosts;

    /// <summary>Pieces not to draw at their stored place, because they are being moved or erased.</summary>
    public IReadOnlyCollection<string> Lifted => _lifted;

    /// <summary>Pieces that a click of the eraser would remove.</summary>
    public IReadOnlyCollection<string> Marked => _marked;

    /// <summary>The brush of the tool, where it touches the map. The Add tool has one while it spreads.</summary>
    public (DecorSurfaceHit At, float Radius)? Brush => _brushAt is { } at && BrushRadius > 0 ? (at, BrushRadius) : null;

    private float BrushRadius => Tool switch
    {
        DecorEditTool.Add => Spread,
        DecorEditTool.Erase => EraseRadius,
        DecorEditTool.Paint => _state.MaskBrushRadius,
        _ => 0,
    };

    /// <summary>The stamps of the stroke being painted.</summary>
    public IReadOnlyList<(Vector3 Center, int? RoomId)> Stroke => _stamps;

    /// <summary>What was painted and does not show in the decoration yet, the stroke at hand included.</summary>
    public IReadOnlyList<DecorPaintSpot> Painted => _painted;

    public DecorEditTool Tool
    {
        get => _tool;
        set
        {
            if (_tool == value || !Enum.IsDefined(value)) return;
            Settle();
            Drop();
            _tool = value;
            Hover = null;
            _state.ActiveMaskBrush = value == DecorEditTool.Paint ? _mask : DecorMaskBrushKind.None;
            if (value != DecorEditTool.Select) Select(null);
            if (value == DecorEditTool.Add && _kit != null) Prepare();
            Changed();
        }
    }

    /// <summary>What the Add tool places. Choosing a kind switches to the tool.</summary>
    public string? Kit
    {
        get => _kit;
        set
        {
            if (value == null || !DecorKitGeometry.IsKnownProp(value)) return;
            if (_kit != value) (_kit, _addTurn, _addScale) = (value, 0, 1);
            Tool = DecorEditTool.Add;
            Prepare();
            Changed();
        }
    }

    /// <summary>Give every added piece its own turn and size.</summary>
    public bool Vary
    {
        get => _vary;
        set { if (_vary == value) return; _vary = value; Prepare(); Changed(); }
    }

    public float AddScale
    {
        get => _addScale;
        set { _addScale = Math.Clamp(value, DecorSolver.MinHandScale, DecorSolver.MaxHandScale); Prepare(); Changed(); }
    }

    /// <summary>How far around the pointer the Add tool strews pieces. Zero places them one by one.</summary>
    public float Spread
    {
        get => _spread;
        set
        {
            // Below the smallest useful brush there is nothing but one at a time.
            _spread = float.IsFinite(value) && value >= MinSpread * .5f ? Math.Clamp(value, MinSpread, MaxSpread) : 0;
            Changed();
        }
    }

    public float EraseRadius
    {
        get => _eraseRadius;
        set { _eraseRadius = Math.Clamp(value, MinEraseRadius, MaxEraseRadius); Changed(); }
    }

    /// <summary>The eraser only takes pieces of the kind it was pressed on.</summary>
    public bool EraseSameKind
    {
        get => _eraseSameKind;
        set { _eraseSameKind = value; Changed(); }
    }

    /// <summary>What the paint tool leaves behind.</summary>
    public DecorMaskBrushKind Mask
    {
        get => _mask;
        set
        {
            if (value == DecorMaskBrushKind.None || !Enum.IsDefined(value)) return;
            _mask = value;
            if (Tool == DecorEditTool.Paint) _state.ActiveMaskBrush = value;
            Changed();
        }
    }

    /// <summary>Wear can be light or heavy. A place is kept clear or it is not.</summary>
    public bool MaskHasStrength => _mask is not (DecorMaskBrushKind.NoDecoration or DecorMaskBrushKind.Erase);

    // =============================================================================================
    //  What is being edited
    // =============================================================================================

    /// <summary>Follows the document and the decoration on screen. <paramref name="shown"/> is null while it is generated.</summary>
    public void SetContext(VmapDocument? doc, DecorSolution? shown, InterpretedMap? map, bool generating = false)
    {
        if (ReferenceEquals(doc, _doc) && ReferenceEquals(shown, _shown) && ReferenceEquals(map, _map) && generating == _generating) return;
        if (!ReferenceEquals(doc, _doc)) { Drop(); Select(null); }
        (_doc, _shown, _map, _generating) = (doc, shown, map, generating);
        if (!generating && _gesture != Gesture.Paint) _painted.Clear();
        _bounds = new(shown?.Pieces ?? []);
        if (!CanUseTool) Drop();
        if (shown != null)
        {
            var here = shown.Pieces.Select(p => p.PieceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (_selection.RemoveAll(id => !here.Contains(id)) > 0) SelectionChanged();
            foreach (string id in _from.Keys.Where(id => !here.Contains(id)).ToArray()) { _from.Remove(id); _to.Remove(id); _lifted.Remove(id); }
            if (Hover != null && !here.Contains(Hover)) Hover = null;
            if (_from.Count > 0) ShowMoved();
        }
        Changed();
    }

    public DecorSolvedPiece? PieceOf(string? id) => DecorWorkspaceModel.FindPieceById(_shown, id);

    public IEnumerable<string> MovableSelection => _selection.Where(id => DecorHandEdits.IsMovable(PieceOf(id)));

    /// <summary>Where a piece stands, with a change that is still being made.</summary>
    public DecorPose? PoseOf(string id)
        => _to.TryGetValue(id, out var pose) ? pose : _doc == null ? null : DecorHandEdits.PoseOf(_shown, _doc.Decor.Recipe, id);

    public bool IsEdited(string id) => _doc != null && DecorHandEdits.IsEdited(_shown, _doc.Decor.Recipe, id);

    public void Select(string? id, bool extend = false)
    {
        if (id != null && _tool != DecorEditTool.Select) Tool = DecorEditTool.Select;
        Settle();
        if (!extend)
        {
            if (_selection.Count == (id == null ? 0 : 1) && (id == null || _selection[0] == id)) return;
            _selection.Clear();
        }
        if (id != null && !_selection.Remove(id)) _selection.Add(id);
        SelectionChanged();
    }

    /// <summary>Selects every piece of the kind that is selected, in its room or on the whole map.</summary>
    public void SelectSimilar(bool wholeMap = false)
    {
        if (_shown == null || PieceOf(_selection.LastOrDefault()) is not { } like) return;
        Settle();
        _selection.Clear();
        _selection.AddRange(_shown.Pieces.Where(p => p.ProfileOrModuleId == like.ProfileOrModuleId && p.LayerKind == like.LayerKind &&
            (wholeMap || p.RoomId == like.RoomId)).Select(p => p.PieceId));
        SelectionChanged();
    }

    // =============================================================================================
    //  Pointer
    // =============================================================================================

    /// <summary>The pointer moved, or the view under it did.</summary>
    public void Point(DecorPointer pointer)
    {
        var last = _pointer;
        bool still = last.Origin == pointer.Origin && last.Direction == pointer.Direction;
        _pointer = pointer;
        if (!CanUseTool || still && _gesture is not Gesture.None) return;
        switch (_gesture)
        {
            case Gesture.Click:
                if (_pressedPiece != null && (Angle(pointer.Direction, _pressed.Direction) > DragAngle ||
                    Vector3.DistanceSquared(pointer.Origin, _pressed.Origin) > 4) && BeginDrag()) DragTo(pointer);
                break;
            case Gesture.Drag:
                DragTo(pointer);
                break;
            case Gesture.Adjust:
                break;
            default:
                // This runs every frame. Nothing to look for while neither the pointer nor anything else changed.
                if (still && _lookedAt == Revision) break;
                if (IsBusy) Sweep(last, pointer);
                Aim(pointer);
                _lookedAt = Revision;
                break;
        }
    }

    // A quick stroke covers a lot of wall between two frames, and none of it may be skipped.
    private void Sweep(DecorPointer from, DecorPointer to)
    {
        if (from.Direction == default) return;
        float width = BrushRadius > 0 ? BrushRadius : 20;
        float away = _brushAt is { } at ? Vector3.Distance(at.Position, from.Origin) : 256;
        float length = Vector3.Distance(from.Direction, to.Direction) * away + Vector3.Distance(from.Origin, to.Origin);
        int steps = (int)Math.Clamp(MathF.Ceiling(length / (width * .5f)), 1, 16);
        for (int i = 1; i < steps; i++)
        {
            float t = i / (float)steps;
            Aim(to with { Origin = Vector3.Lerp(from.Origin, to.Origin, t), Direction = Vector3.Normalize(Vector3.Lerp(from.Direction, to.Direction, t)) });
        }
    }

    /// <summary>The pointer left the 3D view, for a panel or another workspace.</summary>
    public void Leave()
    {
        if (_gesture is Gesture.None or Gesture.Adjust && (Hover != null || _brushAt != null || _marked.Count > 0 || Tool == DecorEditTool.Add && _ghosts.Count > 0))
        {
            Hover = null;
            _brushAt = null;
            _marked.Clear();
            if (Tool == DecorEditTool.Add) _ghosts.Clear();
            Changed();
        }
        // The next Point must look again, even from the same place.
        _pointer = default;
    }

    public void Press(DecorPointer pointer)
    {
        if (!CanUseTool) return;
        Settle();
        if (_gesture != Gesture.None) Cancel();
        _pressed = _pointer = pointer;
        switch (Tool)
        {
            case DecorEditTool.Select:
                _pressedPiece = Pick(pointer)?.PieceId;
                _pressedSelected = false;
                Say(null);
                if (_pressedPiece == null)
                {
                    if (pointer.Extend) return;
                    Select(null);
                    // The room card follows to the room that was clicked.
                    if (_trace(pointer.Origin, pointer.Direction, Reach) is { } wall &&
                        DecorWorkspaceModel.FindRoomAtPoint(_map, wall.Position + wall.Normal * 4) is { } room)
                    {
                        _state.SelectedRoomId = room.Id;
                        Changed();
                    }
                    return;
                }
                _pressedSelected = _selection.Contains(_pressedPiece);
                if (pointer.Extend || !_pressedSelected) Select(_pressedPiece, pointer.Extend);
                if (!_selection.Contains(_pressedPiece)) return;
                _gesture = Gesture.Click;
                break;
            case DecorEditTool.Add:
                if (_kit == null) { Say("Choose what to add first"); return; }
                _gesture = Gesture.Place;
                _placed.Clear();
                _taken.Clear();
                // A second stroke fills the gaps of the first one, and does not pile more on top.
                if (Spread > 0) _taken.AddRange(_shown!.Pieces.Where(p => p.ProfileOrModuleId == _kit).Select(p => p.AnchorPos));
                Aim(pointer);
                break;
            case DecorEditTool.Erase:
                _gesture = Gesture.Erase;
                _eraseKit = EraseSameKind ? (Pick(pointer, movableOnly: true) ?? Nearest(pointer))?.ProfileOrModuleId : null;
                Aim(pointer);
                break;
            case DecorEditTool.Paint:
                _gesture = Gesture.Paint;
                _stamps.Clear();
                Aim(pointer);
                break;
        }
        Changed();
    }

    public void Release()
    {
        var gesture = _gesture;
        if (gesture is Gesture.None or Gesture.Adjust || _doc is not { } doc) return;
        IVmapOp? op = null;
        List<string> select = [];
        switch (gesture)
        {
            case Gesture.Click:
                _gesture = Gesture.None;
                // Pressing one of many keeps them all, so that they can be dragged. A plain click means this one.
                if (_pressedSelected && !_pressed.Extend && _pressedPiece != null && _selection.Count > 1) Select(_pressedPiece);
                return;
            case Gesture.Drag:
                var poses = _to.Where(p => !_blocked.Contains(p.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);
                if (poses.Count == 0) break;
                if (!_copying) { op = DecorHandEdits.Move(doc, _shown, poses); break; }
                var copies = poses.Select(p => DecorHandEdits.CopyOf(_shown, doc.Decor.Recipe, p.Key, p.Value)).OfType<DecorPlacedPiece>().ToList();
                select = [.. copies.Select(c => c.Id)];
                op = DecorHandEdits.Add(doc, copies);
                break;
            case Gesture.Place:
                if (_placed.Count > 0) op = DecorHandEdits.Add(doc, [.. _placed]);
                break;
            case Gesture.Erase:
                if (_lifted.Count > 0) op = DecorHandEdits.Remove(doc, _shown, [.. _lifted]);
                break;
            case Gesture.Paint:
                if (_stamps.Count > 0) op = DecorWorkspaceModel.BuildPaintDecorStrokeOp(doc, _mask, [.. _stamps], _state.MaskBrushRadius,
                    MaskHasStrength ? _state.MaskBrushStrength : 1);
                _stamps.Clear();
                break;
        }
        string? hint = _blocked.Count > 0 ? Hint : null;
        Drop();
        if (op != null) Commit?.Invoke(op);
        if (select.Count > 0 && select.Exists(id => PieceOf(id) != null))
        {
            _selection.Clear();
            _selection.AddRange(select);
            SelectionChanged();
        }
        Say(hint);
        Changed();
    }

    /// <summary>Turns, resizes or widens whatever the tool holds. False when there is nothing to change.</summary>
    public bool Wheel(int notches, bool resize)
    {
        if (!CanUseTool || notches == 0) return false;
        float grow = MathF.Pow(1.1f, notches), turn = notches * 15;
        switch (Tool)
        {
            case DecorEditTool.Erase:
                EraseRadius *= grow;
                Again();
                return true;
            case DecorEditTool.Paint:
                _state.MaskBrushRadius *= grow;
                Changed();
                Again();
                return true;
            case DecorEditTool.Add:
                if (_kit == null || _next == null) return false;
                if (Spread > 0 && !resize)
                {
                    Spread = MathF.Max(MinSpread, Spread * grow);
                    Again();
                    return true;
                }
                if (resize)
                {
                    _addScale = Math.Clamp(_addScale * grow, DecorSolver.MinHandScale, DecorSolver.MaxHandScale);
                    _next.Scale = Math.Clamp(_next.Scale * grow, DecorSolver.MinHandScale, DecorSolver.MaxHandScale);
                }
                else
                {
                    _addTurn = MathF.IEEERemainder(_addTurn + turn, 360);
                    _next.YawDeg += turn;
                }
                Changed();
                Again();
                return true;
            default:
                if (_gesture == Gesture.Drag)
                {
                    foreach (string id in _from.Keys.ToArray()) _from[id] = Turned(_from[id]);
                    Again();
                    return true;
                }
                return Adjust(Turned);
        }

        DecorPose Turned(DecorPose pose) => resize
            ? pose with { Scale = Math.Clamp(pose.Scale * grow, DecorSolver.MinHandScale, DecorSolver.MaxHandScale) }
            : pose with { Turn = pose.Turn + turn };
    }

    // Looks again from the same place, after something other than the pointer changed.
    private void Again()
    {
        var p = _pointer;
        if (p.Direction == default) return;
        _pointer = default;
        Point(p);
    }

    // =============================================================================================
    //  Keys and panel
    // =============================================================================================

    /// <summary>
    /// Changes the pose of every selected piece, on screen at once and in the document after a short pause, so that turning
    /// a wheel or dragging a slider is one step of undo.
    /// </summary>
    public bool Adjust(Func<DecorPose, DecorPose> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (!CanEdit || _gesture is not (Gesture.None or Gesture.Adjust or Gesture.Click)) return false;
        foreach (string id in MovableSelection.ToArray())
            if (PoseOf(id) is { } pose) _from[id] = _to[id] = change(pose);
        if (_to.Count == 0) return false;
        _gesture = Gesture.Adjust;
        _adjustedAt = _now;
        foreach (string id in _to.Keys) _lifted.Add(id);
        ShowMoved();
        return true;
    }

    /// <summary>Called every frame. Stores an adjustment once the user has paused.</summary>
    public void Tick(double seconds)
    {
        _now = seconds;
        if (_gesture == Gesture.Adjust && _now - _adjustedAt > AdjustPause) Settle();
    }

    /// <summary>Stores an adjustment that is still being made.</summary>
    public void Settle()
    {
        if (_gesture != Gesture.Adjust || _doc == null) return;
        var op = DecorHandEdits.Move(_doc, _shown, new Dictionary<string, DecorPose>(_to, StringComparer.OrdinalIgnoreCase),
            _to.Any(p => p.Value.Turn != _from[p.Key].Turn) ? "Turn" : "Resize");
        Drop();
        Commit?.Invoke(op);
        Changed();
    }

    public bool DeleteSelection()
    {
        if (!Ready(out var doc)) return false;
        var ids = _selection.ToArray();
        return Commit?.Invoke(DecorHandEdits.Remove(doc, _shown, ids)) == true;
    }

    /// <summary>Takes away all changes by hand of the selected pieces.</summary>
    public bool ResetSelection() => Ready(out var doc) && Commit?.Invoke(DecorHandEdits.Reset(doc, _shown, [.. _selection])) == true;

    /// <summary>Holds more of the selected piece at the pointer, ready to be placed.</summary>
    public bool PlaceMoreLikeSelection()
    {
        if (!Ready(out var doc) || PieceOf(_selection[^1]) is not { } piece || PoseOf(piece.PieceId) is not { } pose ||
            DecorHandEdits.CopyOf(_shown, doc.Decor.Recipe, piece.PieceId, pose) is not { } copy) return false;
        Kit = copy.KitId;
        (_addTurn, _addScale) = (copy.YawDeg, copy.Scale);
        Prepare();
        Changed();
        return true;
    }

    /// <summary>Grows another shape of every selected piece, in the same place.</summary>
    public bool ReshapeSelection()
    {
        if (!Ready(out var doc) || MovableSelection.LastOrDefault() is not { } id) return false;
        var op = DecorHandEdits.Reshape(doc, _shown, id, out string grown);
        if (Commit?.Invoke(op) != true) return false;
        if (PieceOf(grown) != null) { _selection.Clear(); _selection.Add(grown); SelectionChanged(); }
        return true;
    }

    /// <summary>Another shape for the piece about to be added, or for the selected one. False when there is neither.</summary>
    public bool Another()
    {
        if (Tool != DecorEditTool.Add) return ReshapeSelection();
        if (_kit == null || !CanEdit) return false;
        Prepare();
        Again();
        Changed();
        return true;
    }

    /// <summary>Makes every selected piece another kind. An empty name gives generated pieces their own kind back.</summary>
    public bool SwapSelection(string? kitId)
        => Ready(out var doc) && Commit?.Invoke(DecorHandEdits.Swap(doc, _shown, [.. _selection], kitId)) == true;

    /// <summary>Pins the selected pieces, or unpins them when all of them are pinned.</summary>
    public bool PinSelection()
        => Ready(out var doc) && Commit?.Invoke(DecorHandEdits.Pin(doc, _shown, [.. _selection], _selection.Exists(id => PieceOf(id) is { IsPinned: false }))) == true;

    public bool SetBrightness(float? brightness)
        => Ready(out var doc) && _selection.Where(id => PieceOf(id)?.LayerKind == DecorKitRuleKind.LightFixture).ToArray() is { Length: > 0 } lamps &&
            Commit?.Invoke(DecorHandEdits.SetBrightness(doc, _shown, lamps, brightness)) == true;

    /// <summary>Backs out one step: the gesture, then the tool, then the selection.</summary>
    public bool Cancel()
    {
        if (_gesture is not (Gesture.None or Gesture.Click)) { Drop(); Say(null); Changed(); return true; }
        _gesture = Gesture.None;
        if (Tool != DecorEditTool.Select) { Tool = DecorEditTool.Select; return true; }
        if (_selection.Count == 0) return false;
        Select(null);
        return true;
    }

    // =============================================================================================
    //  Inside
    // =============================================================================================

    private bool Ready(out VmapDocument doc)
    {
        Settle();
        doc = _doc!;
        return CanEdit && _selection.Count > 0 && _gesture is Gesture.None or Gesture.Click;
    }

    /// <summary>The piece under the pointer. Small ones win over the wall panels around them.</summary>
    private DecorSolvedPiece? Pick(DecorPointer p, bool movableOnly = false)
    {
        if (_shown == null || p.Direction == default) return null;
        float reach = _trace(p.Origin, p.Direction, Reach) is { } wall ? Vector3.Distance(wall.Position, p.Origin) + 2 : Reach;
        // A large map has over ten thousand pieces, so only those close to the ray are looked at in detail.
        _bounds.NearRay(p.Origin, p.Direction, reach, NearMiss * 1.1f, _near);
        _nearMovable.Clear();
        foreach (var piece in _near) if (DecorHandEdits.IsMovable(piece)) _nearMovable.Add(piece);
        var exact = DecorPiecePicker.PickClosest(movableOnly ? _nearMovable : _near, p.Origin, p.Direction, reach);
        if (exact is { } hit && DecorHandEdits.IsMovable(hit.Piece)) return hit.Piece;
        if (exact is { } front) reach = MathF.Min(reach, front.Distance + 6);

        // Leaves and strands are thin, so a near miss counts.
        var dir = Vector3.Normalize(p.Direction);
        var side = Vector3.Normalize(Vector3.Cross(dir, MathF.Abs(dir.Z) < .9f ? Vector3.UnitZ : Vector3.UnitX));
        var up = Vector3.Cross(side, dir);
        DecorSolvedPiece? near = null;
        float best = reach;
        for (int i = 0; i < 8; i++)
        {
            var (sin, cos) = MathF.SinCos(i * MathF.Tau / 8);
            var ray = Vector3.Normalize(dir + NearMiss * (cos * side + sin * up));
            if (DecorPiecePicker.PickClosest(_nearMovable, p.Origin, ray, best) is not { } found) continue;
            near = found.Piece;
            best = found.Distance;
        }
        return near ?? exact?.Piece;
    }

    private DecorSolvedPiece? Nearest(DecorPointer p)
        => _trace(p.Origin, p.Direction, Reach) is { } at
            ? _shown?.Pieces.Where(DecorHandEdits.IsMovable).OrderBy(m => Vector3.DistanceSquared(m.AnchorPos, at.Position))
                .FirstOrDefault(m => Reaches(at, m)) : null;

    private void Aim(DecorPointer p)
    {
        if (Tool == DecorEditTool.Select)
        {
            string? over = Pick(p)?.PieceId;
            if (over != Hover) { Hover = over; Changed(); }
            return;
        }
        _brushAt = _trace(p.Origin, p.Direction, Reach);
        Changed();
        switch (Tool)
        {
            case DecorEditTool.Add:
                AimNext();
                break;
            case DecorEditTool.Erase:
                _marked.Clear();
                string? kit = _gesture == Gesture.Erase ? _eraseKit
                    : EraseSameKind ? (Pick(p, movableOnly: true) ?? Nearest(p))?.ProfileOrModuleId : null;
                if (Pick(p, movableOnly: true) is { } under && (kit == null || kit == under.ProfileOrModuleId)) _marked.Add(under.PieceId);
                if (_brushAt is { } at)
                    foreach (string id in DecorHandEdits.Within(_shown, at.Position, EraseRadius, kit))
                        if (PieceOf(id) is { } piece && Reaches(at, piece)) _marked.Add(id);
                if (_gesture != Gesture.Erase) break;
                _lifted.UnionWith(_marked);
                _marked.Clear();
                break;
            case DecorEditTool.Paint:
                if (_gesture != Gesture.Paint || _brushAt is not { } spot) break;
                float apart = _state.MaskBrushRadius * .5f;
                if (_stamps.Count == 0 || Vector3.DistanceSquared(_stamps[^1].Center, spot.Position) >= apart * apart)
                {
                    _stamps.Add((spot.Position, DecorWorkspaceModel.FindRoomAtPoint(_map, spot.Position + spot.Normal * 4)?.Id));
                    _painted.Add(new(spot, _state.MaskBrushRadius, _mask));
                }
                break;
        }
    }

    // The eraser is a ball, and would otherwise reach through a thin wall into the next room.
    private bool Reaches(DecorSurfaceHit from, DecorSolvedPiece piece)
    {
        var a = from.Position + from.Normal * 3;
        var b = piece.AnchorPos + piece.AnchorNormal * 3;
        float far = Vector3.Distance(a, b);
        return far < 6 || _trace(a, (b - a) / far, far - 1) == null;
    }

    private void AimNext()
    {
        _ghosts.Clear();
        foreach (var done in _placed)
            if (DecorSolver.PreviewPlaced(_shown, done) is { } there) _ghosts.Add(new(there, false));
        if (_next == null || _brushAt is not { } at) return;
        (_next.Position, _next.Normal) = (at.Position, at.Normal);
        bool blocked = !Fits(_next.KitId, at.Normal);
        var piece = DecorSolver.PreviewPlaced(_shown, _next.Clone());
        Say(blocked ? WhereItGoes(_next.KitId) : piece == null ? "This is outside the map" : null);
        if (piece == null) return;
        if (_gesture == Gesture.Place && Spread > 0)
        {
            Strew(at, piece);
            return;
        }
        if (_gesture == Gesture.Place && !blocked)
        {
            float apart = MathF.Max(20, Vector3.Distance(piece.BoundsMin, piece.BoundsMax) * .55f);
            if (_placed.Count == 0 || Vector3.DistanceSquared(_placed[^1].Position, at.Position) > apart * apart)
            {
                _placed.Add(_next.Clone());
                _ghosts.Add(new(piece, false));
                Prepare();
            }
            return;
        }
        _ghosts.Add(new(piece, blocked));
    }

    // Fills the brush with pieces that keep a natural distance. Holding it over a place that is full adds nothing.
    private void Strew(DecorSurfaceHit at, DecorSolvedPiece like)
    {
        float apart = MathF.Max(18, Vector3.Distance(like.BoundsMin, like.BoundsMax) * .7f);
        var side = Vector3.Normalize(Vector3.Cross(at.Normal, MathF.Abs(at.Normal.Z) < .9f ? Vector3.UnitZ : Vector3.UnitX));
        var up = Vector3.Cross(side, at.Normal);
        for (int i = 0; i < 24 && _next != null; i++)
        {
            if (_placed.Count >= MostInAStroke) { Say("That is plenty for one stroke. Let go and paint on"); return; }
            // The first one goes where the user points, so that a click always does something.
            float far = _placed.Count == 0 && i == 0 ? 0 : Spread * MathF.Sqrt(_random.NextSingle());
            var (sin, cos) = MathF.SinCos(_random.NextSingle() * MathF.Tau);
            if (Under(at.Position + (side * cos + up * sin) * far, at.Normal, 32, 64) is not { } spot || !Fits(_next.KitId, spot.Normal)) continue;
            if (_taken.Exists(p => Vector3.DistanceSquared(p, spot.Position) < apart * apart)) continue;
            // Not through a wall into the next room.
            var (a, b) = (at.Position + at.Normal * 6, spot.Position + spot.Normal * 6);
            float gap = Vector3.Distance(a, b);
            if (gap > 1 && _trace(a, (b - a) / gap, gap) != null) continue;
            (_next.Position, _next.Normal) = (spot.Position, spot.Normal);
            if (DecorSolver.PreviewPlaced(_shown, _next) is not { } piece) continue;
            _placed.Add(_next.Clone());
            _taken.Add(spot.Position);
            _ghosts.Add(new(piece, false));
            Prepare();
        }
    }

    private void Prepare()
    {
        if (_kit == null) { _next = null; return; }
        var (turn, scale) = (_addTurn, _addScale);
        if (Vary)
        {
            bool grown = DecorHandEdits.Palette.Any(g => g.Group is "Plants" or "Remains" && g.KitIds.Contains(_kit));
            bool floor = DecorSolver.MountOf(_kit) == DecorMount.Floor;
            bool lamp = DecorHandEdits.Palette.Any(g => g.Group == "Lamps" && g.KitIds.Contains(_kit));
            // A lamp or a sign on a wall has to stay upright.
            if (floor && !lamp) turn += _random.NextSingle() * 360;
            else if (grown) turn += _random.NextSingle() * 24 - 12;
            if (grown) scale *= .85f + _random.NextSingle() * .3f;
        }
        _next = DecorHandEdits.NewPlaced(_kit, default, Vector3.UnitZ, turn, Math.Clamp(scale, DecorSolver.MinHandScale, DecorSolver.MaxHandScale));
        // The shape of a piece decides its size, and so how close the next one may stand.
        _next.Seed = _random.Next(1, int.MaxValue);
    }

    private bool BeginDrag()
    {
        if (!DecorHandEdits.IsMovable(PieceOf(_pressedPiece)) || PoseOf(_pressedPiece!) is not { } grabbed)
        {
            Say("Panels and mouldings follow the walls, so they stay in place. You can remove or swap them");
            _pressedPiece = null;
            return false;
        }
        _from.Clear();
        foreach (string id in MovableSelection)
            if (PoseOf(id) is { } pose) _from[id] = pose;
        _copying = _pressed.Duplicate || _pointer.Duplicate;
        _gesture = Gesture.Drag;
        Hover = null;
        if (!_copying) _lifted.UnionWith(_from.Keys);

        // Keep the point that was grabbed under the pointer.
        var (o, d, n) = (_pressed.Origin, Vector3.Normalize(_pressed.Direction), grabbed.Normal);
        var held = grabbed.Position;
        if (_trace(o, d, Reach) is { } wall && Vector3.Dot(wall.Normal, n) > .9f && MathF.Abs(Vector3.Dot(wall.Position - held, n)) < 12) held = wall.Position;
        else if (MathF.Abs(Vector3.Dot(d, n)) > .05f && Vector3.Dot(held - o, n) / Vector3.Dot(d, n) is > 0 and var t) held = o + d * t;
        var offset = grabbed.Position - held;
        _grabStandoff = Math.Clamp(Vector3.Dot(offset, n), -4, 4);
        _grabOffset = offset - n * Vector3.Dot(offset, n);
        var piece = PieceOf(_pressedPiece)!;
        if (_grabOffset.Length() > Vector3.Distance(piece.BoundsMin, piece.BoundsMax) + 16) _grabOffset = default;
        return true;
    }

    private void DragTo(DecorPointer p)
    {
        if (_pressedPiece == null || !_from.TryGetValue(_pressedPiece, out var grabbed)) return;
        // Off the map: stay at the last good place.
        if (_trace(p.Origin, p.Direction, Reach) is not { } hit) return;
        if (_grabOffset != default && Vector3.Dot(hit.Normal, grabbed.Normal) > .95f)
            hit = Under(hit.Position + _grabOffset, hit.Normal) ?? hit;
        var turn = Between(grabbed.Normal, hit.Normal);
        _blocked.Clear();
        string? why = null;
        foreach (var (id, was) in _from)
        {
            string kit = PieceOf(id)?.ProfileOrModuleId ?? "";
            DecorSurfaceHit? at = hit;
            if (id != _pressedPiece)
            {
                var spot = hit.Position + Vector3.Transform(was.Position - grabbed.Position, turn);
                var normal = Vector3.Transform(was.Normal, turn);
                at = Under(spot, normal, 32, 96);
                if (at == null) { _to[id] = was with { Position = spot, Normal = normal }; _blocked.Add(id); why ??= "Some of them have nothing to stand on here"; continue; }
            }
            _to[id] = was with { Position = at.Value.Position + at.Value.Normal * _grabStandoff, Normal = at.Value.Normal };
            // The generator may have found another use for a kit than its usual one.
            if (Fits(kit, at.Value.Normal) || DecorSolver.MountOf(was.Normal) == DecorSolver.MountOf(at.Value.Normal)) continue;
            _blocked.Add(id);
            why = WhereItGoes(kit);
        }
        Say(why);
        ShowMoved();
    }

    /// <summary>Snaps a point to the surface beneath it.</summary>
    private DecorSurfaceHit? Under(Vector3 at, Vector3 normal, float above = 12, float below = 24)
        => _trace(at + normal * above, -normal, above + below) is { } hit && Vector3.Dot(hit.Normal, normal) > .7f ? hit : null;

    private void ShowMoved()
    {
        _ghosts.Clear();
        if (_doc == null) return;
        foreach (var (id, pose) in _to)
        {
            bool blocked = _blocked.Contains(id);
            var piece = DecorHandEdits.Preview(_shown, _doc.Decor.Recipe, id, pose);
            if (piece == null && _gesture == Gesture.Drag && _blocked.Add(id)) Say("This is outside the map");
            if (piece != null) _ghosts.Add(new(piece, blocked));
        }
        Changed();
    }

    private static bool Fits(string kit, Vector3 normal) => DecorSolver.MountOf(kit) == DecorSolver.MountOf(normal);

    private static string WhereItGoes(string kit) => $"{DecorWorkspaceModel.FormatKitIdDisplayName(kit)} goes on " + DecorSolver.MountOf(kit) switch
    {
        DecorMount.Floor => "floors",
        DecorMount.Ceiling => "ceilings",
        _ => "walls",
    };

    private static Quaternion Between(Vector3 a, Vector3 b)
    {
        float dot = Vector3.Dot(a, b);
        if (dot > .9999f) return Quaternion.Identity;
        // Opposite walls: around the vertical, so that nothing ends up upside down.
        if (dot < -.9999f) return Quaternion.CreateFromAxisAngle(MathF.Abs(a.Z) < .9f ? Vector3.UnitZ : Vector3.UnitX, MathF.PI);
        return Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(a, b)), MathF.Acos(dot));
    }

    private static float Angle(Vector3 a, Vector3 b) => Vector3.Cross(Vector3.Normalize(a), Vector3.Normalize(b)).Length();

    private void Drop()
    {
        _gesture = Gesture.None;
        _from.Clear();
        _to.Clear();
        _blocked.Clear();
        _ghosts.Clear();
        _lifted.Clear();
        _marked.Clear();
        _placed.Clear();
        // An abandoned stroke leaves nothing behind. Release has emptied the list of a finished one.
        if (_stamps.Count > 0) _painted.RemoveRange(Math.Max(0, _painted.Count - _stamps.Count), Math.Min(_stamps.Count, _painted.Count));
        _stamps.Clear();
        _copying = false;
        _pressedPiece = null;
        _pointer = default;
    }

    private void SelectionChanged()
    {
        _state.SelectedPieceId = _selection.LastOrDefault();
        if (PieceOf(_state.SelectedPieceId) is { RoomId: > 0 } piece) _state.SelectedRoomId = piece.RoomId;
        Changed();
    }

    private void Say(string? hint)
    {
        if (Hint == hint) return;
        Hint = hint;
        Changed();
    }

    private void Changed() => Revision++;
}
