extends Control

var http_request

#func _ready():
	#Console.add_command('fuck', self, 'print_fuck').set_description('Print fuck')\
		#super.add_argument('name', TYPE_STRING).register()
		
#func print_fuck():
	#Console.write_line('cnm')

# Called every frame. 'delta' is the elapsed time since the previous frame.
#func _process(delta):
#	pass

var town = null

func _load_scene(car):
#	var tt = load(car).instance()
#	tt.set_name("car")
	town = load("res://Main.tscn").instantiate()
#	town.get_node("InstancePos").add_child(tt)
#	town.get_node("Back").connect("pressed", self, "_on_Back_pressed")
	get_parent().add_child(town)
	hide()

#func _onButton():
	#print('加载tga')
	#$TextureRect.texture = get_external_texture(G.base('/cursor_pointer.tga'))
	#print('fuck off')
	
func _onButton2():
#	load_ogg('intro_music')
#	var sii = SiiNunit.new()
#	sii.loadFile()
#	var token = Token.new()
#	print(token.tokenToString(92136531712))
#	print(token.stringToToken('default'))

	print('加载bus1')
	$MbdFile.loads('/map/bus1.mbd')
	return
	
	
	
func get_external_texture(path):
	var img = Image.new()
	var e = img.load(path)
	print(e)
	var texture = ImageTexture.new()
	texture.create_from_image(img)
	return texture

#func load_ogg(file):
	#var path = "./base/%s.ogg" % file
	#var ogg_file = File.new()
	#ogg_file.open(path, File.READ)
	#print(ogg_file.get_length())
	#var bytes = ogg_file.get_buffer(ogg_file.get_length())
	#var stream = AudioStreamOggVorbis.new()
	#stream.data = bytes
	#$AudioStreamPlayer.stream = stream
	#$AudioStreamPlayer.play()
	#ogg_file.close()



func getSystemInfo():
	print("Version:"+ Engine.get_version_info()["string"])
	print("Is debug build:" + str(OS.is_debug_build()))
	print("Executable path:"+ OS.get_executable_path())
	print("User data directory:"+ OS.get_user_data_dir())
	print("Model name:"+ OS.get_model_name())
	print("Processor count:"+ str(OS.get_processor_count()))
	print("Device unique ID:"+ OS.get_unique_id())
	print("Video adapter name:"+ RenderingServer.get_video_adapter_name())
	print("Documents:", OS.get_system_dir(OS.SYSTEM_DIR_DOCUMENTS))
	

func httpRequestTest():
	http_request = HTTPRequest.new()
	add_child(http_request)
	http_request.connect("request_completed", Callable(self, "_http_request_completed"))
	var error = http_request.request("https://anodern.com/file-frp/text/123.json")
	if error != OK:
		push_error("An error occurred in the HTTP request.")
func _http_request_completed(result, response_code, headers, body):
	print('wdnmd')
	var test_json_conv = JSON.new()
	test_json_conv.parse(body.get_string_from_utf8())
	var json = test_json_conv.get_data()
	print(json.result)
