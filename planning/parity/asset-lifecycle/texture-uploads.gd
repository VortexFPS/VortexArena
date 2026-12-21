extends SceneTree

# Run in its own headless process. The optional parallel case can crash the
# dummy renderer. Both variants retain every texture until after the sync.
var gate := Mutex.new()
var serialize := true

func _initialize() -> void:
	serialize = "parallel" not in OS.get_cmdline_user_args()
	call_deferred("exercise")

func make_batch() -> Array[ImageTexture]:
	var source := Image.create(4, 4, false, Image.FORMAT_RGBA8)
	var textures: Array[ImageTexture] = []
	for i in 4096:
		if serialize:
			gate.lock()
		textures.append(ImageTexture.create_from_image(source))
		if serialize:
			gate.unlock()
	return textures

func exercise() -> void:
	for i in 4:
		var first := Thread.new()
		var second := Thread.new()
		if first.start(make_batch) != OK:
			quit(2)
			return
		if second.start(make_batch) != OK:
			first.wait_to_finish()
			quit(2)
			return
		var batches := [make_batch(), first.wait_to_finish(), second.wait_to_finish()]
		RenderingServer.force_sync()
		batches.clear()
		RenderingServer.force_sync()
	print("Upload check completed, serialized=", serialize)
	quit()
