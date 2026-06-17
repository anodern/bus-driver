extends Node3D
class_name VehicleControl

const STEER_AUTO_CENTER_SPEED = 350
const STEER_LIMIT = 0.6

@onready var throttleSlider = get_parent().get_node('Control/InputValue/ThrottleSlider')
@onready var brakeSlider = get_parent().get_node('Control/InputValue/BrakeSlider')
@onready var clutchSlider = get_parent().get_node('Control/InputValue/ClutchSlider')


@export var engine_force_value = 2000.0
@export var speed = 0.0

var steerInput = 0.0
var throttleInput = 0.0
var brakeInput = 0.0
var clutchInput = 0.0

@onready var cameraDriverPos: Node3D = get_node('Body/CameraDriver')



# ================ 6DOF ====================
var Accelerating = false
var Reversing = false

@export var CollisionShapes = []

var IsGrounded = false

@onready var RF_6DOF = $RF_6DOF
@onready var LF_6DOF = $LF_6DOF
@onready var RR_6DOF = $RR_6DOF
@onready var LR_6DOF = $LR_6DOF

@onready var RF_Wheel = $RF_Wheel
@onready var LF_Wheel = $LF_Wheel
@onready var RR_Wheel = $RR_Wheel
@onready var LR_Wheel = $LF_Wheel

# Engine power (multiplies angular motor TARGET VELOCITY): max speed
# Wheel Force Limit (multiplies angular motor FORCE LIMIT): acceleration

var ENGINE_POWER = 60 # Top Speed of 150 km/h
var WHEEL_FORCE_LIMIT = 10000 # 0-100 km/h in 5.9 seconds (asphalt)
var STEER_FORCE = 100


func _ready():
	Steer(0)
	EnableMotor(true)
	
	RF_6DOF.set_param_x(Generic6DOFJoint3D.PARAM_ANGULAR_MOTOR_FORCE_LIMIT, WHEEL_FORCE_LIMIT)
	RR_6DOF.set_param_x(Generic6DOFJoint3D.PARAM_ANGULAR_MOTOR_FORCE_LIMIT, WHEEL_FORCE_LIMIT)
	LF_6DOF.set_param_x(Generic6DOFJoint3D.PARAM_ANGULAR_MOTOR_FORCE_LIMIT, WHEEL_FORCE_LIMIT)
	LR_6DOF.set_param_x(Generic6DOFJoint3D.PARAM_ANGULAR_MOTOR_FORCE_LIMIT, WHEEL_FORCE_LIMIT)







@onready var body = $Body



func _physics_process(delta):
	var fwd_mps = (body.linear_velocity) * transform.basis.x
	
	speed = body.linear_velocity.length()
	
	
	
	if Input.is_action_pressed("throttle"):
		if Input.is_action_pressed('rapid_action'):
			throttleInput = lerp(throttleInput, 1.0, 0.1)
		else:
			throttleInput = lerp(throttleInput, 0.4, 0.08)
	else:
		throttleInput = lerp(throttleInput, 0.0, 0.5);


	if Input.is_action_pressed("brake"):
		if Input.is_action_pressed('rapid_action'):
			brakeInput = lerp(brakeInput, 1.0, 0.5)
		else:
			brakeInput = lerp(brakeInput, 0.4, 0.08)
	else:
		brakeInput = lerp(brakeInput, 0.0, 0.8);
		
		
	if Input.is_action_pressed('clutch'):
		clutchInput = lerp(clutchInput, 0, 0.2)
	else:
		clutchInput = lerp(clutchInput, 1, 0.02)
		
	
	if Input.is_action_pressed('steer_left'):
		if steerInput >=0 && steerInput < 1:
			if speed < 20:
				steerInput = lerp(steerInput, 1.2 - abs(speed)/20, 0.018)
			else:
				steerInput = lerp(steerInput, 0.2, 0.018)
		else:
			if steerInput < 0:
				steerInput = lerp(steerInput, 1, 0.02)
	else:
		if steerInput > 0:
			steerInput = lerp(steerInput, 0, abs(speed) / STEER_AUTO_CENTER_SPEED)
	# 右转
	if Input.is_action_pressed('steer_right'):
		if steerInput <=0 && steerInput > -1:
			# 正在右边
			if speed < 20:
				steerInput = lerp(steerInput, -1.2 + abs(speed)/20, 0.018)
			else:
				steerInput = lerp(steerInput, -0.2, 0.018)
		else:
			# 正在左边 快速回正
			if steerInput > 0:
				steerInput = lerp(steerInput, -1, 0.02)
	else:
		# 按照速度自动回正
		if steerInput < 0:
			steerInput = lerp(steerInput, 0, abs(speed) / STEER_AUTO_CENTER_SPEED)
			
			
	if Input.is_action_pressed("handbrake"):
		#print("brake")
		HandBrake(0)
		
		
	
	throttleSlider.value = throttleInput
	brakeSlider.value = brakeInput
	clutchSlider.value = clutchInput
	
	Steer(-steerInput * STEER_LIMIT)
	
	if throttleInput > 0.01:
		Accelerate(throttleInput)
		Accelerating = true
	if throttleInput < 0.01 && Accelerating:
		Accelerate(0)
		Accelerating = false
		
	if brakeInput > 0.01:
		Reverse(brakeInput)
		Reversing = true
	if brakeInput < 0.01 && Reversing:
		Reverse(0)
		Reversing = false
	



func EnableMotor(enable):
	RF_6DOF.set_flag_x(Generic6DOFJoint3D.FLAG_ENABLE_MOTOR, enable)
	LF_6DOF.set_flag_x(Generic6DOFJoint3D.FLAG_ENABLE_MOTOR, enable)
	RR_6DOF.set_flag_x(Generic6DOFJoint3D.FLAG_ENABLE_MOTOR, enable)
	LR_6DOF.set_flag_x(Generic6DOFJoint3D.FLAG_ENABLE_MOTOR, enable)
	
func Steer(Amount):
	#var angle = 0.523599 # 30 degrees
	var angle = 0.7853 # 45 degrees
	
	if Amount < 0.01 and Amount > -0.01:
		RF_6DOF.set_param_y(Generic6DOFJoint3D.PARAM_ANGULAR_LOWER_LIMIT, 0)
		RF_6DOF.set_param_y(Generic6DOFJoint3D.PARAM_ANGULAR_UPPER_LIMIT, 0)
		
		LF_6DOF.set_param_y(Generic6DOFJoint3D.PARAM_ANGULAR_LOWER_LIMIT, 0)
		LF_6DOF.set_param_y(Generic6DOFJoint3D.PARAM_ANGULAR_UPPER_LIMIT, 0)

	else:
		if Amount > 0:
			RF_6DOF.set_param_y(Generic6DOFJoint3D.PARAM_ANGULAR_UPPER_LIMIT, angle * Amount)
			LF_6DOF.set_param_y(Generic6DOFJoint3D.PARAM_ANGULAR_UPPER_LIMIT, angle * Amount)
		else:
			RF_6DOF.set_param_y(Generic6DOFJoint3D.PARAM_ANGULAR_LOWER_LIMIT, angle * Amount)
			LF_6DOF.set_param_y(Generic6DOFJoint3D.PARAM_ANGULAR_LOWER_LIMIT, angle * Amount)

		RF_6DOF.set_param_y(Generic6DOFJoint3D.PARAM_ANGULAR_MOTOR_TARGET_VELOCITY, Amount * STEER_FORCE)
		LF_6DOF.set_param_y(Generic6DOFJoint3D.PARAM_ANGULAR_MOTOR_TARGET_VELOCITY, Amount * STEER_FORCE)

	
func Accelerate(Amount):
	if Amount <= 0.01:
		EnableMotor(false)
	else:
		EnableMotor(true)
		print(-Amount * ENGINE_POWER)
		RF_6DOF.set_param_x(Generic6DOFJoint3D.PARAM_ANGULAR_MOTOR_TARGET_VELOCITY, -Amount * ENGINE_POWER * 10)
		LF_6DOF.set_param_x(Generic6DOFJoint3D.PARAM_ANGULAR_MOTOR_TARGET_VELOCITY, -Amount * ENGINE_POWER)
		RR_6DOF.set_param_x(Generic6DOFJoint3D.PARAM_ANGULAR_MOTOR_TARGET_VELOCITY, Amount * ENGINE_POWER)
		LR_6DOF.set_param_x(Generic6DOFJoint3D.PARAM_ANGULAR_MOTOR_TARGET_VELOCITY, -Amount * ENGINE_POWER)
	
func Reverse(Amount):
	if Amount <= 0.01:
		EnableMotor(false)
	else:
		EnableMotor(true)
		print(Amount * ENGINE_POWER)
		RF_6DOF.set_param_x(Generic6DOFJoint3D.PARAM_ANGULAR_MOTOR_TARGET_VELOCITY, Amount * ENGINE_POWER)
		LF_6DOF.set_param_x(Generic6DOFJoint3D.PARAM_ANGULAR_MOTOR_TARGET_VELOCITY, Amount * ENGINE_POWER)
		RR_6DOF.set_param_x(Generic6DOFJoint3D.PARAM_ANGULAR_MOTOR_TARGET_VELOCITY, Amount * ENGINE_POWER)
		LR_6DOF.set_param_x(Generic6DOFJoint3D.PARAM_ANGULAR_MOTOR_TARGET_VELOCITY, Amount * ENGINE_POWER)	
	
func HandBrake(Amount):
	EnableMotor(true)
	RF_6DOF.set_param_x(Generic6DOFJoint3D.PARAM_ANGULAR_MOTOR_TARGET_VELOCITY, Amount)
	LF_6DOF.set_param_x(Generic6DOFJoint3D.PARAM_ANGULAR_MOTOR_TARGET_VELOCITY, Amount)
	RR_6DOF.set_param_x(Generic6DOFJoint3D.PARAM_ANGULAR_MOTOR_TARGET_VELOCITY, Amount)
	LR_6DOF.set_param_x(Generic6DOFJoint3D.PARAM_ANGULAR_MOTOR_TARGET_VELOCITY, Amount)
