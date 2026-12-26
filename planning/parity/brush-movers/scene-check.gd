extends SceneTree
# Exercise the native snapshot-to-mesh path. See README.md for the local test commands.
# Headless Godot exposes scene transforms, surface materials and visibility, but no pixels.

# Visible inline models after gametype filtering, rotating brushes, translating brushes.
# The latter two counts exclude doors and lifts activated by the separate travel check.
const CASES := {
	"_hudsetup": [1, 0, 0],
	"afterslime": [4, 4, 0],
	"catharsis": [4, 0, 0],
	"courtfun": [0, 0, 0],
	"courtfun-rc": [1, 0, 0],
	"darkzone": [19, 5, 8],
	"erbium": [8, 6, 0],
	"finalrage": [2, 0, 0],
	"fuse": [2, 0, 2],
	"glowplant": [8, 4, 0],
	"go": [8, 0, 0],
	"leave_em_behind": [4, 0, 4],
	"runningmanctf": [2, 2, 0],
	"solarium": [1, 0, 0],
	"space-elevator": [14, 2, 0],
	"stormkeep": [4, 0, 1],
	"stormkeep-rc": [15, 0, 1],
	"techassault": [17, 3, 0],
	"warfare": [1, 0, 0],
	"xoylent": [4, 0, 2],
}
const TRAVEL := {
	"warfare": ["elevator", 320.0],
	"erbium": ["elevator1", 516.0],
	"space-elevator": ["func_door1", 136.0],
}
var scenario: String
var started := Time.get_ticks_msec()
var brushes: Array[Node]
var phase := 0
var saw_travel := false
var initial := {}
var moved := {}
var prop_count := 0
var frames := 0

func _initialize() -> void:
	scenario = OS.get_cmdline_user_args()[0]
	if not CASES.has(scenario):
		printerr("Unknown brush check ", scenario)
		quit(1)
		return
	root.add_child.call_deferred(load("res://Main.tscn").instantiate())

func _process(_delta: float) -> bool:
	if Time.get_ticks_msec() - started > 90000:
		printerr("Brush check timed out on ", scenario, " at phase ", phase)
		quit(2)
		return false
	frames += 1
	var spec: Array = CASES[scenario]
	if phase == 0:
		brushes = root.find_children("Brush_*", "MeshInstance3D", true, false)
		if brushes.size() != spec[0] or (brushes.is_empty() and (frames < 150 or not root.find_child("ent#*", true, false))):
			return false
		for node in brushes:
			var mesh := node as MeshInstance3D
			if not mesh.is_visible_in_tree() or mesh.mesh.get_surface_count() == 0:
				return false
			for i in mesh.mesh.get_surface_count():
				if mesh.get_active_material(i) == null:
					printerr("Missing material on ", mesh.name, " surface ", i)
					quit(1)
					return false
		print("Brush check ", scenario, " visible meshes ", brushes.size())
		phase = 1
		return false

	if phase == 1:
		if not check_motion(spec):
			return false
		if not TRAVEL.has(scenario):
			quit(0)
			return false
		root.find_child("Console", true, false).call("Submit", "cmd usetarget " + TRAVEL[scenario][0])
		phase = 2
		return false

	var travel: float = TRAVEL[scenario][1]

	# The lifts and door leaves have zero pivots. Other objects on these maps
	# rotate around non-zero X coordinates and are outside the travel check.
	var highest := 0.0
	var lowest := 0.0
	for node in brushes:
		if not is_instance_valid(node) or not node.is_visible_in_tree():
			printerr("Lost a visible brush during travel on ", scenario)
			quit(1)
			return false
		var pos: Vector3 = node.position
		if is_zero_approx(pos.x) and is_zero_approx(pos.z):
			highest = maxf(highest, pos.y)
			lowest = minf(lowest, pos.y)
	if highest > 1 and highest < travel - 1:
		saw_travel = true
	if phase == 2 and absf(highest - travel) < 0.01:
		if scenario == "space-elevator" and absf(lowest + travel) >= 0.01:
			return false
		print("Brush check opened ", scenario, " vertical offsets ", lowest, " to ", highest)
		phase = 3
	elif phase == 3 and highest == 0 and lowest == 0:
		print("Brush check returned ", scenario, " intermediate pose seen ", saw_travel)
		quit(0 if saw_travel else 1)
	return false

# Validate the live model instances. The turbines' parent brushes have no faces, and
# the placeholder box used for a missing model must not count as a loaded prop.
func check_motion(spec: Array) -> bool:
	if initial.is_empty():
		var props: Array[Node3D] = []
		if scenario == "xoylent" or scenario == "darkzone":
			for node in root.find_children("ent#*", "Node3D", true, false):
				var prop := node as Node3D
				if scenario == "xoylent":
					if not prop.position.is_equal_approx(Vector3(1210, 128, -64)):
						continue
					if not is_equal_approx(prop.basis.x.length(), 8.0):
						continue
				elif absf(prop.position.x - 296) > 0.01:
					continue
				var children := prop.find_children("*", "MeshInstance3D", true, false)
				if children.size() != 1:
					continue
				var mesh := children[0] as MeshInstance3D
				if not mesh.is_visible_in_tree() or not mesh.mesh is ArrayMesh or mesh.mesh.get_surface_count() == 0:
					continue
				for i in mesh.mesh.get_surface_count():
					if mesh.get_active_material(i) == null:
						return false
				props.append(prop)
			if props.size() != (1 if scenario == "xoylent" else 12):
				return false
			print("Brush check ", scenario, " visible model props ", props.size())
		for prop in props:
			initial[prop] = prop.transform
		prop_count = props.size()
		for brush in brushes:
			initial[brush] = brush.transform

	var spinning := 0
	var rotating := 0
	var translating := 0
	for node in initial:
		if not is_instance_valid(node) or not node.is_visible_in_tree():
			printerr("Lost a visible model during motion on ", scenario)
			quit(1)
			return false
		var start: Transform3D = initial[node]
		if not node.basis.is_equal_approx(start.basis):
			moved[node] = "rotate"
		elif node.position.distance_to(start.origin) > 0.05:
			moved[node] = "translate"
		if not moved.has(node):
			continue
		if node in brushes:
			if moved[node] == "rotate":
				rotating += 1
			else:
				translating += 1
		elif moved[node] == "rotate":
			spinning += 1
	if rotating != spec[1] or translating != spec[2]:
		return false
	if scenario == "xoylent" and spinning != 1:
		return false
	if scenario == "darkzone" and spinning != 10:
		return false
	print("Brush check ", scenario, " spinning props ", spinning, "/", prop_count,
		" rotating brushes ", rotating, " translating brushes ", translating)
	return true
