extends SceneTree

# A remote client must finish loading the requested map and still have a real
# background job when we request shutdown. A timer alone can miss that window.
var started := Time.get_ticks_msec()
var loaded := false
var streamer: Node
var map: String

func _initialize() -> void:
	map = OS.get_cmdline_user_args()[0]
	root.add_child.call_deferred(load("res://Main.tscn").instantiate())

func _process(_delta: float) -> bool:
	if Time.get_ticks_msec() - started > 60000:
		printerr("No live asset work detected on ", map, " loaded=", loaded)
		quit(2)
		return false
	if not loaded:
		streamer = root.find_child("AssetStreamer", true, false)
		loaded = streamer != null and root.find_child("Brush_*", true, false) != null
		return false
	var active: int = streamer.call("ActiveJobCount")
	if active > 0:
		print("Lifecycle check ", map, " quitting during ", active, " active jobs")
		quit(0)
	return false
