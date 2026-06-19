extends Camera3D

@export var move_speed := 8.0
@export var fast_move_multiplier := 4.0
@export var mouse_sensitivity := 0.002
@export var scroll_speed := 2.0
@export var orbit_distance := 10.0
@export var pan_sensitivity := 0.002

var rotating := false
var panning := false
var orbiting := false

var _view_distance := 10.0
var _orbit_pivot := Vector3.ZERO
var _has_orbit_pivot := false

func _ready():
	current = true
	_view_distance = orbit_distance
	Input.mouse_mode = Input.MOUSE_MODE_VISIBLE

func _unhandled_input(event):
	if event is InputEventMouseButton:
		if event.button_index == MOUSE_BUTTON_RIGHT:
			rotating = event.pressed
			_update_mouse_mode()
		elif event.button_index == MOUSE_BUTTON_MIDDLE:
			panning = event.pressed
			_update_mouse_mode()
		elif event.button_index == MOUSE_BUTTON_LEFT:
			if event.pressed and event.alt_pressed:
				orbiting = true
				if not _has_orbit_pivot:
					_refresh_orbit_pivot()
				_update_mouse_mode()
			elif not event.pressed:
				orbiting = false
				_update_mouse_mode()
		elif event.pressed:
			var scroll_sign := 0.0
			if event.button_index == MOUSE_BUTTON_WHEEL_UP:
				scroll_sign = 1.0
			elif event.button_index == MOUSE_BUTTON_WHEEL_DOWN:
				scroll_sign = -1.0

			if scroll_sign != 0.0:
				_move_along_view(scroll_sign * scroll_speed * event.factor)

	if event is InputEventKey:
		if event.keycode == KEY_ALT and not event.pressed and orbiting:
			orbiting = false
			_update_mouse_mode()

	if event is InputEventMouseMotion:
		if orbiting and Input.is_key_pressed(KEY_ALT):
			_apply_orbit(event.relative)
		elif panning:
			_apply_pan(event.relative)
		elif rotating:
			rotate_y(-event.relative.x * mouse_sensitivity)
			rotate_object_local(Vector3.RIGHT, -event.relative.y * mouse_sensitivity)

	if event.is_action_pressed("ui_cancel"):
		rotating = false
		panning = false
		orbiting = false
		_update_mouse_mode()

func _process(delta):
	if not rotating:
		return

	var dir := Vector3.ZERO

	if Input.is_key_pressed(KEY_W):
		dir -= global_transform.basis.z
	if Input.is_key_pressed(KEY_S):
		dir += global_transform.basis.z
	if Input.is_key_pressed(KEY_A):
		dir -= global_transform.basis.x
	if Input.is_key_pressed(KEY_D):
		dir += global_transform.basis.x
	if Input.is_key_pressed(KEY_Q):
		dir -= global_transform.basis.y
	if Input.is_key_pressed(KEY_E):
		dir += global_transform.basis.y

	if dir != Vector3.ZERO:
		global_position += dir.normalized() * _current_move_speed() * delta

func _current_move_speed() -> float:
	if Input.is_key_pressed(KEY_SHIFT):
		return move_speed * fast_move_multiplier
	return move_speed

func _update_mouse_mode() -> void:
	if rotating or panning or orbiting:
		Input.mouse_mode = Input.MOUSE_MODE_CAPTURED
	else:
		Input.mouse_mode = Input.MOUSE_MODE_VISIBLE

func _refresh_orbit_pivot() -> void:
	_orbit_pivot = global_position - global_transform.basis.z * _view_distance
	_has_orbit_pivot = true

func _apply_orbit(relative: Vector2) -> void:
	var offset := global_position - _orbit_pivot
	if offset.length_squared() < 0.0001:
		offset = -global_transform.basis.z * _view_distance

	offset = offset.rotated(Vector3.UP, -relative.x * mouse_sensitivity)

	var right := Vector3.UP.cross(offset)
	if right.length_squared() > 0.0001:
		right = right.normalized()
		var pitched := offset.rotated(right, -relative.y * mouse_sensitivity)
		if pitched.normalized().dot(Vector3.UP) < 0.99 and pitched.normalized().dot(Vector3.UP) > -0.99:
			offset = pitched

	global_position = _orbit_pivot + offset
	look_at(_orbit_pivot, Vector3.UP)
	_view_distance = offset.length()

func _apply_pan(relative: Vector2) -> void:
	var scale := _view_distance * pan_sensitivity
	var delta := (-global_transform.basis.x * relative.x + global_transform.basis.y * relative.y) * scale
	global_position += delta
	if _has_orbit_pivot:
		_orbit_pivot += delta

func _move_along_view(distance: float) -> void:
	if Input.is_key_pressed(KEY_SHIFT):
		distance *= fast_move_multiplier
	global_position -= global_transform.basis.z * distance
	_view_distance = clampf(_view_distance - distance, 0.5, 10000.0)
