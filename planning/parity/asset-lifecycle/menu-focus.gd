extends SceneTree

# Exercise the real intro and the viewport's keyboard handling without a window.
var frame := 0
var dialog: Control
var ok: Button

func _initialize() -> void:
	root.add_child.call_deferred(load("res://Main.tscn").instantiate())

func key(code: Key, shift := false) -> void:
	for down in [true, false]:
		var event := InputEventKey.new()
		event.keycode = code
		event.shift_pressed = shift
		event.pressed = down
		root.push_input(event)

func fail(message: String) -> bool:
	printerr("Menu focus check failed: ", message)
	quit(1)
	return false

func _process(_delta: float) -> bool:
	frame += 1
	match frame:
		5:
			dialog = root.find_child("DialogDisclaimer", true, false)
			if not dialog or dialog.can_process() or root.gui_get_focus_owner() != null:
				return fail("expected an inactive disclaimer during the intro")
			key(KEY_ENTER)
		150:
			if not is_instance_valid(dialog) or not dialog.can_process():
				return fail("the disclaimer did not survive the intro")
			ok = root.gui_get_focus_owner() as Button
			if not ok or not dialog.is_ancestor_of(ok) or ok.name != "DisclaimerOK":
				return fail("OK did not receive initial focus")
			key(KEY_TAB, true)
		151:
			var focused := root.gui_get_focus_owner()
			if not focused is CheckBox or not dialog.is_ancestor_of(focused):
				return fail("Shift+Tab did not reach the preference checkbox")
			key(KEY_TAB)
		152:
			if root.gui_get_focus_owner() != ok:
				return fail("Tab did not return to OK")
			key(KEY_ENTER)
		155:
			if is_instance_valid(dialog):
				return fail("Enter did not dismiss the disclaimer")
			print("Menu focus check passed")
			quit(0)
	return false
