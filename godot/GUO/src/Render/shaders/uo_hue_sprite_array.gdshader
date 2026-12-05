// --meshbatch-array: a batched sprite run over the atlas pages as one
// Texture2DArray, so a texture change no longer ends the run. The layer rides
// in CUSTOM0.x, which only a mesh carries (BatchProbe measured a canvas_item
// shader reading it). Everything else is uo_hue.gdshader: the same hue unpack,
// the same flat normal, nearest sampling (project rule 7).

shader_type canvas_item;
render_mode blend_premul_alpha, unshaded;

#include "uo_hue_core.gdshaderinc"

uniform sampler2DArray sprite_pages : filter_nearest, repeat_disable;

varying flat float atlas_layer;

void vertex() {
	// COLOR is still the untouched vertex colour here; by fragment() the
	// texture has already been multiplied in. See the include's header.
	packed_hue = COLOR;
	// Upstream's batcher gives every sprite the flat normal (0, 0, 1).
	land_normal = vec3(0.0, 0.0, 1.0);
	atlas_layer = CUSTOM0.x;
}

void fragment() {
	COLOR = uo_shade(texture(sprite_pages, vec3(UV, atlas_layer)), SCREEN_UV, SCREEN_PIXEL_SIZE);
	COLOR.rgb = uo_gump_relief_array(COLOR.rgb, UV, sprite_pages, atlas_layer, SCREEN_UV, SCREEN_PIXEL_SIZE);
}
