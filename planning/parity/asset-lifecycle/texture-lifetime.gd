extends SceneTree

# No game scene, .NET callbacks, network, warmup workers or map data. Compare
# immediately dropping the last reference with keeping it through a render sync.
func _initialize() -> void:
	call_deferred("exercise")

func exercise() -> void:
	var retain := "retain" in OS.get_cmdline_user_args()
	var source := Image.create(4, 4, false, Image.FORMAT_RGBA8)
	var batch: Array[ImageTexture] = []
	for i in 16:
		for j in 1024:
			var texture := ImageTexture.create_from_image(source)
			if retain:
				batch.append(texture)
			texture = null
		RenderingServer.force_sync()
		batch.clear()
		RenderingServer.force_sync()
	print("Texture check completed, retain=", retain)
	quit()
