// vegetation_billboard.gdshader — camera-POSITION-facing billboard for `vegetation.def` models.
//
// The shipped vegetation models are ONE planar mesh each, lying in the model XY plane
// (z == 0) with the tree's real-world size baked into the vertices; the instance record only
// carries a world position / normal / model index / grey tint. So the renderer puts one
// MultiMeshInstance3D per model and this shader expands the model-space XY plane into a
// vertical, yaw-only billboard that faces the CAMERA POSITION — not the camera orientation.
//
// Original behaviour (author-confirmed): rotating the view does not move/rotate the trees; only
// translating the camera makes them turn to face it. That is exactly "face the camera position":
// the billboard yaw is a function of (camera position - tree position), so a pure rotation leaves
// it unchanged, while any camera translation updates it.
//
// Local-space convention (MultiMesh instance transform = identity basis + world position):
//   * VERTEX.xy  = billboard offsets in metres (mesh X = width, mesh Y = height / up)
//   * MODEL_MATRIX[3] = the instance root in world space
// With `skip_vertex_transform` the vertex stage receives model-space VERTEX and must write
// view-space VERTEX/NORMAL itself; the engine still projects with PROJECTION_MATRIX.
//
// Alpha: the source materials are `bus.dif.a.asmooth.fx` cutouts (alpha_ref 0.5) — alpha
// scissor keeps the whole pass in the opaque depth-writing path, so 16k instances still sort
// correctly against the ground and batched billboards never need per-instance transparency sort.
//
// Shading: `unshaded`. The original already bakes the vegetation lighting into the sprite colour
// (sprite_item_t colour = terrain lightmap * (0.5 + 0.35 * noise)); re-applying Godot's dynamic
// lighting on top of that would double-darken the billboards. It also avoids the known
// incompatibility between `skip_vertex_transform` and the Forward+ lit path, where the custom
// view-space billboard vertex produces a black surface (verified by screenshot: the same shader
// renders correct albedo with `unshaded`, black with the lit modes).
shader_type spatial;
render_mode skip_vertex_transform, unshaded, cull_disabled, depth_draw_opaque;

uniform sampler2D albedo_texture : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
// Linear multiplier copied from the source material's albedo tint (Modern: `albedo_tint`,
// Classic: StandardMaterial3D.AlbedoColor converted back to linear). Note: NOT `source_color`,
// because the value already comes from the material data, not from an sRGB colour picker.
uniform vec4 albedo_color = vec4(1.0);
uniform float alpha_scissor : hint_range(0.0, 1.0) = 0.5;
// 0 = ignore the MultiMesh custom data, 1 = multiply by the instance grey tint (the original
// per-instance brightness: lightmap * (0.5 + 0.35 * noise), packed as 0xAARRGGBB).
uniform float tint_strength : hint_range(0.0, 1.0) = 1.0;
// Exposure gain: an unshaded surface is not attenuated by the scene lights, so a small gain puts
// vegetation in the same tone-mapped range as the lit terrain around it.
uniform float brightness : hint_range(0.0, 3.0) = 1.0;

varying vec3 v_tint;

void vertex() {
	// Tree root in world space (MODEL_MATRIX includes the MultiMesh instance translation).
	vec3 origin_world = MODEL_MATRIX[3].xyz;
	// Camera position in world space, derived from the inverse view matrix (vertex-stage safe).
	vec3 camera_world = INV_VIEW_MATRIX[3].xyz;

	// Yaw-only facing: horizontal direction from the tree to the camera position. Because this
	// depends only on the camera POSITION, rotating the view leaves the quad untouched; moving the
	// camera re-orients it — the original engine behaviour.
	vec2 to_camera = camera_world.xz - origin_world.xz;
	float distance_xz = length(to_camera);
	vec2 forward_xz = distance_xz > 0.0001 ? to_camera / distance_xz : vec2(0.0, 1.0);
	vec3 billboard_right = vec3(forward_xz.y, 0.0, -forward_xz.x);

	vec3 world_position = origin_world
		+ billboard_right * VERTEX.x
		+ vec3(0.0, 1.0, 0.0) * VERTEX.y;
	// `skip_vertex_transform`: VERTEX must be written in view space.
	VERTEX = (VIEW_MATRIX * vec4(world_position, 1.0)).xyz;
	// View-space normal facing the camera (unused by the unshaded surface, kept well-formed).
	NORMAL = vec3(0.0, 0.0, 1.0);
	v_tint = mix(vec3(1.0), INSTANCE_CUSTOM.rgb, tint_strength);
}

void fragment() {
	vec4 tex = texture(albedo_texture, UV);
	ALBEDO = tex.rgb * albedo_color.rgb * v_tint * brightness;
	ALPHA = tex.a * albedo_color.a;
	ALPHA_SCISSOR_THRESHOLD = alpha_scissor;
}
