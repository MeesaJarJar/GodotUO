// --meshbatch-array: the picking id-mirror (ADR-0023) over the sprite page
// array. The id rides the vertex colour, as the rectangle mirror shader has
// it; the page layer rides CUSTOM0.x, so one mesh can name the objects of
// every atlas page in frame order.

shader_type canvas_item;
render_mode blend_disabled, unshaded;

uniform sampler2DArray sprite_pages : filter_nearest, repeat_disable;

varying flat float atlas_layer;
varying flat vec3 id;

void vertex() {
	atlas_layer = CUSTOM0.x;
	// fragment COLOR already has the texture multiplied in, so the id is read
	// from the vertex colour here, exactly as the rectangle mirror shader does.
	id = COLOR.rgb;
}

void fragment() {
	if (texture(sprite_pages, vec3(UV, atlas_layer)).a < 0.5) { discard; }
	COLOR = vec4(id, 1.0);
}
