extends Node
class_name OrbitCamera

const CAMERA_MOUSE_ROTATION_SPEED = 0.006
const CAMERA_ZOOM_SPEED = 0.5
# A minimum angle lower than or equal to -90 breaks movement if the player is looking upward.
const CAMERA_X_ROT_MIN = -1.553343  # -20 deg
const CAMERA_X_ROT_MAX =  0.349066 # 89 deg
const CAMERA_DISTANCE_MIN = 0.6
const CAMERA_DISTANCE_MAX = 40.0

const CAMERA_MODE_FIRST = 0
const CAMERA_MODE_ORBIT = 1
const CAMERA_MODE_FOLLOW = 2
const CAMERA_MODE_FIXED = 3

@export var cameraMode = 1

var camera_x_rot = 0.0

var distanceTo = 10
var distance = 10
var canRotate = false

@onready var camera_base = get_parent().get_node('CameraBase')
@onready var camera_rot = camera_base.get_node("CameraRot")
@onready var camera_spring_arm = camera_rot.get_node("SpringArm3D")
@onready var camera_camera = camera_spring_arm.get_node("Camera3D")

@onready var target = get_parent().get_node("VehicleDemo/Body")
@onready var cameraDriverPos = target.get_node("CameraDriver")

func _init():
#	Input.set_mouse_mode(Input.MOUSE_MODE_CAPTURED)
	return
	

func _physics_process(delta):
	match cameraMode:
		CAMERA_MODE_FIRST:
			pass
		CAMERA_MODE_ORBIT:
			distance = lerp(distance, distanceTo, 0.1)
			camera_spring_arm.spring_length = distance
			camera_base.global_transform.origin = target.global_transform.origin

	

	
func _input(event):
	if event.is_action_pressed('camera_first'):
		print('camera_first')
		camera_spring_arm.remove_child(camera_camera)
		cameraDriverPos.add_child(camera_camera)
		camera_camera.position = Vector3(0,0,0)
		
	elif event.is_action_pressed('camera_orbit'):
		print('camera_orbit')
		cameraDriverPos.remove_child(camera_camera)
		camera_spring_arm.add_child(camera_camera)
		
	elif event.is_action_pressed('camera_follow'):
		print('camera_follow')
		
	elif event.is_action_pressed('camera_fixed'):
		print('camera_fixed')
	
	if event is InputEventMouseMotion && canRotate:
		rotate_camera(event.relative * CAMERA_MOUSE_ROTATION_SPEED)
	if event is InputEventMouseButton:
		if event.is_pressed():
			if event.button_index == MOUSE_BUTTON_RIGHT:
				canRotate = true
			if event.button_index == MOUSE_BUTTON_WHEEL_UP:
				distanceTo -= CAMERA_ZOOM_SPEED
			if event.button_index == MOUSE_BUTTON_WHEEL_DOWN:
				distanceTo += CAMERA_ZOOM_SPEED
		else:
			canRotate = false
			

func rotate_camera(move):
	camera_base.rotate_y(-move.x)
	# After relative transforms, camera needs to be renormalized.
#	camera_base.orthonormalize()
	camera_x_rot = camera_x_rot - move.y
	camera_x_rot = clamp(camera_x_rot, CAMERA_X_ROT_MIN, CAMERA_X_ROT_MAX)
	camera_rot.rotation.x = camera_x_rot
	
	cameraDriverPos.rotate_y(-move.x)
	cameraDriverPos.rotation.x = camera_x_rot
	
	
