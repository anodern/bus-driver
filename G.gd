extends Node

var cache: Cache

func _ready():
	cache = Cache.new()
	

func getBase():
	var pt
	pt = OS.get_executable_path()
	var ind = pt.rfind('/')
	pt = pt.substr(0, ind) + '/base'
	return pt

func base(spath):
	return './base' + spath

static func isFlag(res: int, flag: int):
	return (res & flag) == flag

const MAX_15B = 1 << 15
const MAX_16B = 1 << 16

const MAX_31B = 1 << 31
const MAX_32B = 1 << 32

static func signint_16(unsigned):
	return (unsigned + MAX_15B) % MAX_16B - MAX_15B
	
static func signint_32(unsigned):
	return (unsigned + MAX_31B) % MAX_32B - MAX_31B

static func printError(e):
	var res: String
	match e:
		0:
			res = 'OK'
		1:
			res = 'FAILED\tGeneric error.'
		2:
			res = 'ERR_UNAVAILABLE\tUnavailable error.'
		3:
			res = 'ERR_UNCONFIGURED\tUnconfigured error.'
		4:
			res = 'ERR_UNAUTHORIZED\tUnauthorized error.'
		5:
			res = 'ERR_PARAMETER_RANGE_ERROR\tParameter range error.'
		6:
			res = 'ERR_OUT_OF_MEMORY\tOut of memory (OOM) error.'
		7:
			res = 'ERR_FILE_NOT_FOUND\tFile: Not found error.'
		8:
			res = 'ERR_FILE_BAD_DRIVE\tFile: Bad drive error.'
		9:
			res = 'ERR_FILE_BAD_PATH\tFile: Bad path error.'
		10:
			res = 'ERR_FILE_NO_PERMISSION\tFile: No permission error.'
		11:
			res = 'ERR_FILE_ALREADY_IN_USE\tFile: Already in use error.'
		12:
			res = "ERR_FILE_CANT_OPEN\tFile: Can't open error."
		13:
			res = "ERR_FILE_CANT_WRITE\tFile: Can't write error."
		14:
			res = "ERR_FILE_CANT_READ\tFile: Can't read error."
		15:
			res = "ERR_FILE_UNRECOGNIZED\tFile: Unrecognized error."
		16:
			res = "ERR_FILE_CORRUPT\tFile: Corrupt error."
		17:
			res = "ERR_FILE_MISSING_DEPENDENCIES\tFile: Missing dependencies error."
		18:
			res = "ERR_FILE_EOF\tFile: End of file (EOF) error."
		19:
			res = "ERR_CANT_OPEN\tCan't open error."
		20:
			res = "ERR_CANT_CREATE\tCan't create error."
		21:
			res = "ERR_QUERY_FAILED\tQuery failed error."
		22:
			res = "ERR_ALREADY_IN_USE\tAlready in use error."
		23:
			res = "ERR_LOCKED\tLocked error."
		24:
			res = "ERR_TIMEOUT\tTimeout error."
		25:
			res = "ERR_CANT_CONNECT\tCan't connect error."
		26:
			res = "ERR_CANT_RESOLVE\tCan't resolve error."
		27:
			res = "ERR_CONNECTION_ERROR\tConnection error."
		28:
			res = "ERR_CANT_ACQUIRE_RESOURCE\tCan't acquire resource error."
		29:
			res = "ERR_CANT_FORK\tCan't fork process error."
		30:
			res = "ERR_INVALID_DATA\tInvalid data error."
		31:
			res = "ERR_INVALID_PARAMETER\tInvalid parameter error."
		32:
			res = "ERR_ALREADY_EXISTS\tAlready exists error."
		33:
			res = "ERR_DOES_NOT_EXIST\tDoes not exist error."
		34:
			res = "ERR_DATABASE_CANT_READ\tDatabase: Read error."
		35:
			res = "ERR_DATABASE_CANT_WRITE\tDatabase: Write error."
		36:
			res = "ERR_COMPILATION_FAILED\tCompilation failed error."
		37:
			res = "ERR_METHOD_NOT_FOUND\tMethod not found error."
		38:
			res = "ERR_LINK_FAILED\tLinking failed error."
		39:
			res = "ERR_SCRIPT_FAILED\tScript failed error."
		40:
			res = "ERR_CYCLIC_LINK\tCycling link (import cycle) error."
		41:
			res = "ERR_INVALID_DECLARATION\tInvalid declaration error."
		42:
			res = "ERR_DUPLICATE_SYMBOL\tDuplicate symbol error."
		43:
			res = "ERR_PARSE_ERROR\tParse error."
		44:
			res = "ERR_BUSY\tBusy error."
		45:
			res = "ERR_SKIP\tSkip error."
		46:
			res = "ERR_HELP\tHelp error."
		47:
			res = "ERR_BUG\tBug error."
		48:
			res = "ERR_PRINTER_ON_FIRE\tPrinter on fire error. (This is an easter egg, no engine methods return this error code.)"
	print(res)

class RoadLook:
	var roadSize: float    # 宽度
	var roadOffset: float  # 偏移(隔离带)
	var textureLeft: float
	var textureRight: float
	var doubleWLine: bool
	var whiteStyle: int  # byte
	var centerLine: int  # byte
	var useWhiteDiv2: bool
	var aiLaneCount: int  # byte
	var actorLaneCount: int  # byte
	var oneWay: bool
	var name: String
	
	func _init(vs):
		roadSize=float(vs[0].replace(' ', ''))
		roadOffset=float(vs[1].replace(' ', ''))
		textureLeft=float(vs[2].replace(' ', ''))
		textureRight=float(vs[3].replace(' ', ''))
		if vs[4].replace(' ', '') == 'true':
			doubleWLine = true
		else:
			doubleWLine = false
		whiteStyle=int(vs[5].replace(' ', ''))
		centerLine=int(vs[6].replace(' ', ''))
		if vs[7].replace(' ', '') == 'true':
			useWhiteDiv2 = true
		else:
			useWhiteDiv2 = false
		aiLaneCount=int(vs[8].replace(' ', ''))
		actorLaneCount=int(vs[9].replace(' ', ''))
		if vs[10].replace(' ', '') == 'true':
			oneWay = true
		else:
			oneWay = false
		name=vs[11]

class TerrainProfile:
	var name: String
	var height = []
	var step = []

class Cache:
	var tobjs = {}
	var mats = {}
	var pmds = {}
	
	var pdds = []
	var pddModels = []
	var models = []
	var roads = []
	var road_sidewalks = []
	var road_materials = []
	var road_side_materials = []
	
	var terrain_materials = []
	var terrain_profiles = []
	
	func _init():
		pass
	
	var loadWorldThread: Thread
	var loadModelThread: Thread
	var loadMutex: Mutex
	
	func loadWorld():
		loadMutex = Mutex.new()
		print(Time.get_unix_time_from_system())
		loadWorldThread = Thread.new()
		loadModelThread = Thread.new()
		loadWorldThread.start(Callable(self, '_load_world_thread'))
		loadModelThread.start(Callable(self, 'loadModelList'))
	
	func _load_world_thread():
		#loadPddList()
#		loadModelList()
		#print('load world OK')
		print(Time.get_unix_time_from_system())
		
	func _exit_tree():
		loadWorldThread.wait_to_finish()
		loadModelThread.wait_to_finish()
	#
	#func loadPddList():
		#var def = DefFile.new('/def/world/prefab.def')
		#var prefabCount = int(def.res['prefab_count'])
		#
##		loadMutex.lock()
		#pdds.resize(prefabCount)
		#pddModels.resize(prefabCount)
##		loadMutex.unlock()
		#
		#for i in prefabCount:
			#var path = def.res['prefab%s'%i]
			#if path == '""':
				#continue
			#path = path.replace('"', '')
			#pdds[i] = PddFile.new(path.replace('.pmd', '.pdd'))
			#pddModels[i] = PmdLoader.loadModel(path)
		
		
	#func loadModelList():
		#var def = DefFile.new('/def/world/model.def')
		#var count = int(def.res['model_count'])
		#
##		loadMutex.lock()
		#models.resize(count)
##		loadMutex.unlock()
		#
		#for i in count:
			#var line:String = def.res['model%s'%i]
			#if line == '""':
				#continue
			#var sp = line.split('|', false)
			#var pmdPath = sp[1].replace(' ', '').replace('"', '')
			#models[i] = PmdLoader.loadModel(pmdPath)
	#
		#print('load model OK')
		#print(Time.get_unix_time_from_system())
	
		
	#func loadRoadList():
		#var def = DefFile.new('/def/world/road.def')
		#var lookCount = int(def.res['road_look_count'])
##		loadMutex.lock()
		#roads.resize(lookCount)
##		loadMutex.unlock()
		#for i in lookCount:
			#var data: String = def.res['road_look_data%s'%i]
			#if data == '""':
				#continue
			#data = data.replace('"', '').replace('\t', '')
			#roads[i] = RoadLook.new(data.split(';'))
			#
		#var sidewalkCount = int(def.res['sidewalk_material_count'])
		#road_sidewalks.resize(sidewalkCount)
		#for i in sidewalkCount:
			#var data: String = def.res['sidewalk%s'%i]
			#if data == '""':
				#continue
			#data = data.replace('"', '').replace('\t', '')
			#road_sidewalks[i] = G.cache.getMat(data)
			#
		#var materialCount = int(def.res['material_count'])
		#road_materials.resize(materialCount)
		#road_side_materials.resize(materialCount)
		#for i in materialCount:
			#var data: String = def.res['material%s'%i]
			#if data == '""':
				#continue
			#data = data.replace('"', '').replace('\t', '').replace(' ', '')
			#var datas = data.split('|')
			#road_materials[i] = G.cache.getMat(datas[0])
			#road_side_materials[i] = G.cache.getMat(datas[1])
	
	# 加载地形
	#func loadTerrainList():
		#var def = DefFile.new('/def/world/terrain.def')
		#
		## 加载地形材质
		#var matCount = int(def.res['material_count'])
		#terrain_materials.resize(matCount)
		#for i in matCount:
			#var data = def.res['material%s'%i]
			#if data == '""':
				#continue
			#terrain_materials[i] = G.cache.getMat(data.replace('"', ''))
		#
		## 加载地形数据
		#var profileCount = int(def.res['profile_count'])
		#terrain_profiles.resize(profileCount)
		#
		#for i in profileCount:
			#terrain_profiles[i] = TerrainProfile.new()
			#terrain_profiles[i].name = def.res['profile_name%s'%i].replace('"', '')
			#
			#var heightstr:String = def.res['profile_height%s'%i].replace('"', '').replace(' ', '').replace('\t', '')
			#var stepstr:String = def.res['profile_step%s'%i].replace('"', '').replace(' ', '').replace('\t', '')
			#
			#var heights = heightstr.split(';')
			#var steps = stepstr.split(';')
			#
			#terrain_profiles[i].height.resize(heights.size())
			#terrain_profiles[i].step.resize(steps.size())
			#for j in heights.size():
				#terrain_profiles[i].height[j] = float(heights[j])
				#terrain_profiles[i].step[j] = float(steps[j])
			
	
	#func getMat(path):
		#if path in mats:
			#return mats[path]
		#else:
			#var matTest = MatFile.new(path)
			#mats[path] = matTest.material
			#return matTest.material
	
	#func getTobj(path):
		#if path in tobjs:
			#return tobjs[path]
		#else:
			#var tobj = TobjFile.new(path)
			#tobjs[path] = tobj
			#return tobj
			
	#func getPmd(path):
		#if path in pmds:
			#return pmds[path]
		#else:
			#var pmd = PmdFile.new(path)
			#pmds[path] = pmd
			#return pmd
		
