extends Node
class_name VehicleLoader

var vehBody: VehicleBody3D

var wheelFL: VehicleWheel3D
var wheelFR: VehicleWheel3D
var wheelRL: VehicleWheel3D
var wheelRR: VehicleWheel3D

var template = null

func loads(pmdPath):
	vehBody = get_parent().get_node('VehicleBody3D')
	
	wheelFL = VehicleWheel3D.new()
	wheelFR = VehicleWheel3D.new()
	wheelRL = VehicleWheel3D.new()
	wheelRR = VehicleWheel3D.new()
	wheelFL.name = 'WheelFL'
	wheelFR.name = 'WheelFR'
	wheelRL.name = 'WheelRL'
	wheelRR.name = 'WheelRR'
	

	
	var model = PmdLoader.loadModel(pmdPath)
	vehBody.add_child(model)
	
	# 获取碰撞体
	var vehColl = PmcFile.new(pmdPath.replace('.pmd', '.pmc'))
	var colBlock:PmcFile.PmcBlock = vehColl.collisions[0]
	var box = BoxShape3D.new()
	box.extents = colBlock.size/2
	var coll = vehBody.get_node('CollisionShape3D')
	coll.shape = box
	coll.rotation = colBlock.rotation.get_euler()
	var tempColNode = Node3D.new()
	model.add_child(tempColNode)
	tempColNode.position = colBlock.center
	
	# 旋转vehicleModel
	model.rotate(Vector3.UP, PI)
	
	var vis:Node3D = model.get_node('vis')
	var fl = vis.get_node('wheel_f_0')
	var fr = vis.get_node('wheel_f_1')
	var rl = vis.get_node('wheel_r_0')
	var rr = vis.get_node('wheel_r_1')
	
	# 设定旋转后的位置
	coll.position = vehBody.to_local(tempColNode.global_transform.origin)
	tempColNode.queue_free()
	
	wheelFL.position = vehBody.to_local(fl.global_transform.origin)
	wheelFR.position = vehBody.to_local(fr.global_transform.origin)
	wheelRL.position = vehBody.to_local(rl.global_transform.origin)
	wheelRR.position = vehBody.to_local(rr.global_transform.origin)
	
	wheelFL.add_child(PmdLoader.loadModel('/vehicle/wheel/10/wheel.pmd'))
	var wlModel = PmdLoader.loadModel('/vehicle/wheel/10/wheel.pmd')
	wlModel.rotate(Vector3.UP, PI)
	wheelFR.add_child(wlModel)
	
	wheelRL.add_child(PmdLoader.loadModel('/vehicle/wheel/10r/wheel.pmd'))
	wlModel = PmdLoader.loadModel('/vehicle/wheel/10r/wheel.pmd')
	wlModel.rotate(Vector3.UP, PI)
	wheelRR.add_child(wlModel)

	vehBody.add_child(wheelFL)
	vehBody.add_child(wheelFR)
	vehBody.add_child(wheelRL)
	vehBody.add_child(wheelRR)
	
	wheelFL.use_as_steering = true
	wheelFR.use_as_steering = true
	wheelRL.use_as_traction = true
	wheelRR.use_as_traction = true
	
	configWheel(wheelFL)
	configWheel(wheelFR)
	configWheel(wheelRL)
	configWheel(wheelRR)
	
	vehBody.global_translate(Vector3(0,0.5,0))
	vehBody.sleeping = false
	
	return
	


func load6DOF(pmdPath):
	#template = load("res://VehicleDemo.tscn").instance()
	#get_parent().add_child(template)
	
	
	template = load("res://VehicleDemo.tscn").instantiate()
	var body = template.get_node("Body")
	get_parent().add_child(template)
	
	wheelFL = template.get_node("LF_Wheel")
	wheelFR = template.get_node("RF_Wheel")
	wheelRL = template.get_node("LR_Wheel")
	wheelRR = template.get_node("RR_Wheel")
	#wheelFL.name = 'WheelFL'
	#wheelFR.name = 'WheelFR'
	#wheelRL.name = 'WheelRL'
	#wheelRR.name = 'WheelRR'
	

	
	var model = PmdLoader.loadModel(pmdPath)
	body.add_child(model)
	
	# 获取碰撞体
	var vehColl = PmcFile.new(pmdPath.replace('.pmd', '.pmc'))
	var colBlock: PmcFile.PmcBlock = vehColl.collisions[0]
	
	var box = BoxShape3D.new()
	box.extents = colBlock.size/2
	
	var coll = body.get_node('CollisionShape3D')
	coll.shape = box
	coll.rotation = colBlock.rotation.get_euler()
	
	var tempColNode = Node3D.new()
	model.add_child(tempColNode)
	tempColNode.position = colBlock.center
	
	# 旋转vehicleModel
	model.rotate(Vector3.UP, PI)
	
	var vis:Node3D = model.get_node('vis')
	
	
	
	var fl = vis.get_node('wheel_f_0')
	var fr = vis.get_node('wheel_f_1')
	var rl = vis.get_node('wheel_r_0')
	var rr = vis.get_node('wheel_r_1')
	
	# 设定旋转后的位置
	coll.position = body.to_local(tempColNode.global_transform.origin)
	tempColNode.queue_free()
	
	wheelFL.position = body.to_local(fl.global_transform.origin)
	wheelFR.position = body.to_local(fr.global_transform.origin)
	wheelRL.position = body.to_local(rl.global_transform.origin)
	wheelRR.position = body.to_local(rr.global_transform.origin)
	
	wheelFL.add_child(PmdLoader.loadModel('/vehicle/wheel/10/wheel.pmd'))
	var wlModel = PmdLoader.loadModel('/vehicle/wheel/10/wheel.pmd')
	wlModel.rotate(Vector3.UP, PI)
	wheelFR.add_child(wlModel)
	
	wheelRL.add_child(PmdLoader.loadModel('/vehicle/wheel/10r/wheel.pmd'))
	wlModel = PmdLoader.loadModel('/vehicle/wheel/10r/wheel.pmd')
	wlModel.rotate(Vector3.UP, PI)
	wheelRR.add_child(wlModel)

	# vehBody.add_child(wheelFL)
	# vehBody.add_child(wheelFR)
	# vehBody.add_child(wheelRL)
	# vehBody.add_child(wheelRR)
	
	# wheelFL.use_as_steering = true
	# wheelFR.use_as_steering = true
	# wheelRL.use_as_traction = true
	# wheelRR.use_as_traction = true
	
	# configWheel(wheelFL)
	# configWheel(wheelFR)
	# configWheel(wheelRL)
	# configWheel(wheelRR)
	
	body.global_translate(Vector3(0,0.5,0))
	# vehBody.sleeping = false
	
	
	
	return
	
	
func configWheel(wheel: VehicleWheel3D):
	wheel.suspension_stiffness = 50
	wheel.suspension_max_force = 5000
	wheel.damping_compression = 0.3
	wheel.damping_relaxation = 0.6
	
func _on_Button2_pressed():
	load6DOF('/vehicle/driveable/remark/remark.pmd')
	
