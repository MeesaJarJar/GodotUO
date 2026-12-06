// Ported from ClassicUO's IsometricWorld.fx (BSD-2-Clause), pixel shader path.
//
// Shared by uo_hue.gdshader and uo_hue_blend.gdshader. The two differ only in
// how the result reaches the framebuffer -- the first lets the hardware blend
// it, the second blends by hand because ClassicUO's effects ask for equations
// Godot has no fixed mode for. The hueing itself is identical, so it lives
// here and neither copy can drift from the other.
//
// ClassicUO hues a sprite by treating the source pixel's red channel as a
// brightness index into a 32-entry palette row, then looking that row up in
// hues.mul. This reproduces that exactly; the mode constants, the thresholds
// and the palette geometry are all upstream's values, not new ones.
//
// HOW THE HUE GETS HERE
//
// Upstream sends (hue, mode, alpha) as a per-vertex TEXCOORD1. A Godot canvas
// item has no custom vertex attribute, so ADR-0002 packs the same three values
// into the per-quad modulate colour. Two measured facts shape that packing --
// see launchers\dev\render_probe.bat and launchers\dev\batcher_probe.bat,
// which re-measure both:
//
//   * COLOR in fragment() has ALREADY been multiplied by the texture, so the
//     raw modulate is captured in vertex() and carried across in a varying.
//   * the channels are 8-bit, so a 12-bit hue index needs two of them. In one
//     channel it comes back off by up to 3 -- a silently wrong colour.
//
//   R  hue index >> 8        B  mode, circle-of-transparency in bit 7
//   G  hue index & 0xFF      A  alpha, 0..1
//
// LAND AND LAND_COLOR
//
// Both multiply by get_light(normal), and a canvas quad has no normal. ADR-0004
// settles it: the world mesh carries upstream's vertex normal in CUSTOM0, and
// it arrives interpolated as `land_normal`, which get_light normalises and
// lights per pixel exactly as the .fx does. Every other shader writes the
// batcher's flat normal (0, 0, 1). Measured by launchers\dev\mesh_probe.bat: a
// canvas_item shader does read CUSTOM0 from a mesh drawn with
// canvas_item_add_mesh, which is not documented for the 2D renderer.

const int NONE = 0;
const int HUED = 1;
const int PARTIAL_HUED = 2;
const int HUE_TEXT_NO_BLACK = 3;
const int HUE_TEXT = 4;
const int LAND = 5;
const int LAND_COLOR = 6;
const int SPECTRAL = 7;
const int SHADOW = 8;
const int LIGHTS = 9;
const int EFFECT_HUED = 10;
const int GUMP = 20;

const float HUE_ROWS = 1024.0;
const float HUE_COLUMNS = 16.0;
const float HUE_WIDTH = 32.0;
const float HUES_PER_TEXTURE = HUE_ROWS * HUE_COLUMNS;

// hues.mul as a texture: 16 palettes across, 1024 down, 32 entries each.
uniform sampler2D hue_texture : filter_nearest, repeat_disable;

// The coloured-light table, used only by the LIGHTS mode.
uniform sampler2D light_texture : filter_nearest, repeat_disable;

// Only the LAND paths read this; SetBrightlight drives it from the profile's
// TerrainShadowsLevel.
uniform float brightlight = 0.0;

uniform float circle_of_transparency_radius = 0.0;
uniform vec2 circle_of_transparency_center = vec2(0.0, 0.0);

// PORT DEVIATION (GUO): pointer light + gump relief. Only the UI pass sets
// ui_gump_pass, so world sprites keep their existing lighting.
uniform vec2 ui_cursor = vec2(-100000.0, -100000.0);
uniform float ui_cursor_strength = 0.0;
uniform float ui_cursor_radius = 260.0;
uniform float gump_relief = 0.0;
uniform float ui_gump_pass = 0.0;

// PORT DEVIATION (GUO): art-derived normals for the canvas path (web and
// Compatibility). The slope comes from the sprite's own luminance, so no baked
// normal map is needed. art_relief 0 leaves the lighting expression exactly as
// upstream's; art_light defaults to upstream's fixed direction.
uniform float art_relief = 0.0;
uniform vec3 art_light = vec3(0.0, 0.70710678, 0.70710678);
// PORT DEVIATION (GUO): the Depth World's specular strength, so one slider
// drives the canvas highlight too.
uniform float art_specular = 1.0;

varying vec4 packed_hue;

// PORT DEVIATION (GUO): water render modes, ADR-0037. Inert under Classic.
#include "uo_water.gdshaderinc"

// Upstream's IN.Normal: the vertex normal, interpolated, not yet normalised.
varying vec3 land_normal;

// Upstream's LIGHT_DIRECTION; renamed, as that is a built-in of canvas_item.
const vec3 UO_LIGHT_DIRECTION = vec3(0.0, 1.0, 1.0);

vec3 get_rgb(float gray, float hue) {
	float half_pixel_x = (1.0 / (HUE_COLUMNS * HUE_WIDTH)) * 0.5;
	float hue_column_width = 1.0 / HUE_COLUMNS;
	float hue_start = fract(hue / HUE_COLUMNS);

	float x_pos = hue_start + gray / HUE_COLUMNS;
	x_pos = clamp(x_pos, hue_start + half_pixel_x,
			hue_start + hue_column_width - half_pixel_x);

	float y_pos = mod(hue, HUES_PER_TEXTURE) / (HUES_PER_TEXTURE - 1.0);

	return texture(hue_texture, vec2(x_pos, y_pos)).rgb;
}

// Upstream's get_light. Written in upstream's order rather than the tidier
// `mix(base, 0.85355339, 1 - bright)`: the two are equal in real arithmetic and
// not in floats, and this is the one the .fx evaluates.
// PORT DEVIATION (GUO): art-derived normals. art_light keeps z at 0.70710678,
// so a flat surface reads the same base as upstream's fixed direction and only
// the slopes change; at art_relief 0 both branches are skipped and the
// expression is upstream's exactly. `art_n` is the per-pixel normal the caller
// derived from the art (see uo_shade).
float get_light_n(vec3 art_n) {
	vec3 light = normalize(UO_LIGHT_DIRECTION);
	vec3 normal = normalize(land_normal);
	if (art_relief > 0.0 && ui_gump_pass < 0.5) {
		light = normalize(art_light);
		normal = normalize(mix(normal, art_n, art_relief));
	}
	float base = (max(dot(normal, light), 0.0) / 2.0) + 0.5;

	return base + ((brightlight * (base - 0.85355339)) - (base - 0.85355339));
}

float get_light() {
	return get_light_n(vec3(0.0, 0.0, 1.0));
}

vec3 get_colored_light(float shader_index, float gray) {
	return texture(light_texture, vec2(gray, (shader_index - 0.5) / 63.0)).rgb;
}

// Each including shader assigns `packed_hue = COLOR;` in its own vertex(),
// rather than calling a helper here. Godot rejects a varying assigned from
// anywhere but vertex() or fragment() outright -- "Varying may not be
// assigned in the 'uo_vertex' function" -- so the one duplicated line is the
// price of sharing the rest of this file.

// Returns what upstream's pixel shader returns: `color * alpha`, which is a
// PREMULTIPLIED colour. Both callers must blend it as such -- upstream runs
// under XNA's BlendState.AlphaBlend, which is (One, InverseSourceAlpha).
// PORT DEVIATION (GUO): gump relief. The slope comes from the art's own
// luminance gradient, lit by the pointer. ui_gump_pass is only set for the UI
// pass, so world sprites are untouched.
vec3 uo_gump_relief_apply(vec3 rgb, float lr, float ld, vec2 screen_uv, vec2 screen_pixel_size) {
	vec3 n = normalize(vec3(-lr * 6.0, -ld * 6.0, 1.0));
	vec2 pixel = screen_uv * (1.0 / screen_pixel_size);
	vec2 to_cursor = ui_cursor - pixel;
	float fall = clamp(1.0 - length(to_cursor) / ui_cursor_radius, 0.0, 1.0);
	fall *= fall;
	float lit = max(0.0, dot(n.xy, normalize(to_cursor + vec2(0.0001))));
	float k = lit * fall * ui_cursor_strength * gump_relief;
	// Multiplicative relief cannot lift near-black art (paperdoll and status
	// frames are dark), so half the effect is an additive warm highlight: at
	// full strength even a black bevel catches the pointer.
	vec3 warm = vec3(0.42, 0.39, 0.33);
	return clamp(rgb * (1.0 + k * 0.9) + warm * (k * 0.6), 0.0, 1.0);
}


// PORT DEVIATION (GUO): real depth for the UI pass. The relief below only
// re-lights a flat texture; this is the parallax that actually moves the art.
// The height is the sprite's own luminance, so a bevel, a stone frame or a
// coin edge leans toward the pointer and the pixels behind it shift the other
// way -- the same idea as the Depth World's parallax, applied to a gump.
float uo_gump_height(sampler2D tex, vec2 uv) {
	vec4 c = texture(tex, uv);
	return dot(c.rgb, vec3(0.299, 0.587, 0.114)) * c.a;
}

vec2 uo_gump_parallax(sampler2D tex, vec2 uv, vec2 screen_uv, vec2 screen_pixel_size) {
	if (ui_gump_pass < 0.5 || gump_relief < 0.001 || ui_cursor_strength < 0.001) {
		return uv;
	}
	vec2 pixel = screen_uv * (1.0 / screen_pixel_size);
	vec2 to_cursor = ui_cursor - pixel;
	float fall = clamp(1.0 - length(to_cursor) / ui_cursor_radius, 0.0, 1.0);
	if (fall < 0.05) {
		return uv;
	}
	float h = uo_gump_height(tex, uv);
	vec2 texel = 1.0 / vec2(textureSize(tex, 0));
	vec2 dir = length(to_cursor) > 0.001 ? normalize(to_cursor) : vec2(0.0);
	// Six texels at full height and full strength: enough to be unmistakably
	// three-dimensional on a 44 px gump, small enough not to leave the sprite.
	vec2 shifted = uv + vec2(dir.x, -dir.y) * texel * (h * 6.0 * fall * gump_relief);
	return clamp(shifted, vec2(0.0005), vec2(0.9995));
}
vec3 uo_gump_relief(vec3 rgb, vec2 tex_uv, sampler2D tex, vec2 screen_uv, vec2 screen_pixel_size) {
	if (ui_gump_pass < 0.5 || ui_cursor_strength < 0.001 || gump_relief < 0.001) {
		return rgb;
	}
	vec2 texel = 1.0 / vec2(textureSize(tex, 0));
	float lr = dot(texture(tex, tex_uv + vec2(texel.x, 0.0)).rgb, vec3(0.299, 0.587, 0.114))
		- dot(texture(tex, tex_uv - vec2(texel.x, 0.0)).rgb, vec3(0.299, 0.587, 0.114));
	float ld = dot(texture(tex, tex_uv + vec2(0.0, texel.y)).rgb, vec3(0.299, 0.587, 0.114))
		- dot(texture(tex, tex_uv - vec2(0.0, texel.y)).rgb, vec3(0.299, 0.587, 0.114));
	return uo_gump_relief_apply(rgb, lr, ld, screen_uv, screen_pixel_size);
}

// The same relief for a Texture2DArray sprite (--meshbatch-array): the slope
// samples the sprite's own layer, so a gump drawn from the atlas array still
// catches the pointer highlight.
vec3 uo_gump_relief_array(vec3 rgb, vec2 tex_uv, sampler2DArray tex, float layer, vec2 screen_uv, vec2 screen_pixel_size) {
	if (ui_gump_pass < 0.5 || ui_cursor_strength < 0.001 || gump_relief < 0.001) {
		return rgb;
	}
	vec2 texel = 1.0 / vec2(textureSize(tex, 0).xy);
	vec3 base = vec3(0.299, 0.587, 0.114);
	float lr = dot(texture(tex, vec3(tex_uv + vec2(texel.x, 0.0), layer)).rgb, base)
		- dot(texture(tex, vec3(tex_uv - vec2(texel.x, 0.0), layer)).rgb, base);
	float ld = dot(texture(tex, vec3(tex_uv + vec2(0.0, texel.y), layer)).rgb, base)
		- dot(texture(tex, vec3(tex_uv - vec2(0.0, texel.y), layer)).rgb, base);
	return uo_gump_relief_apply(rgb, lr, ld, screen_uv, screen_pixel_size);
}

vec4 uo_shade(vec4 color, vec2 screen_uv, vec2 screen_pixel_size) {
	if (color.a == 0.0) {
		discard;
	}

	// PORT DEVIATION (GUO): art-derived normal for this sprite, from the
	// luminance of its own pixels. Screen-space derivatives cost two
	// instructions and no extra fetches, so this works on every canvas path
	// (the web export included). The art is isometric, so rotate the gradient
	// onto the light axes exactly as the Depth World's surface pass does.
	vec3 art_n = vec3(0.0, 0.0, 1.0);
	if (art_relief > 0.0 && ui_gump_pass < 0.5) {
		float h = dot(color.rgb, vec3(0.299, 0.587, 0.114)) * color.a;
		float hx = dFdx(h);
		float hy = dFdy(h);
		vec2 g = clamp(vec2(hx + hy, hy - hx) * (0.70710678 * 4.0), vec2(-1.0), vec2(1.0));
		art_n = normalize(vec3(-g, 1.0));
	}

	// Unpack. The 8-bit channels arrive as n/255, so scaling by 255 and
	// rounding recovers the byte exactly.
	float hue = floor(packed_hue.r * 255.0 + 0.5) * 256.0
			+ floor(packed_hue.g * 255.0 + 0.5);
	int raw_mode = int(floor(packed_hue.b * 255.0 + 0.5));
	float alpha = packed_hue.a;

	// Bit 7 of the mode byte carries circle-of-transparency, which upstream
	// signals by adding 1.0 to the alpha component. Alpha has to stay inside
	// 0..1 to survive the channel, so the flag moved to the spare bit.
	bool use_trans = (raw_mode & 0x80) != 0;
	// PORT DEVIATION (GUO): bit 6 marks a Wet tile under a water style.
	bool water = (raw_mode & WATER_BIT) != 0;
	int mode = raw_mode & 0x3F;
	// With the water bit, bit 5 marks a seabed floor (WaterRender.FloorBit); no mode reaches 32.
	bool water_floor = water && (raw_mode & WATER_FLOOR_BIT) != 0;
	if (water_floor) {
		mode -= WATER_FLOOR_BIT;
	}

	if (alpha == 0.0) {
		discard;
	}

	if (mode >= GUMP) {
		mode -= GUMP;

		if (color.r < 0.02) {
			hue = 0.0;
		}
	}

	if (mode == HUED || (mode == PARTIAL_HUED
			&& color.r == color.g && color.r == color.b)) {
		color.rgb = get_rgb(color.r, hue);
	} else if (mode == HUE_TEXT_NO_BLACK) {
		if (color.r > 0.04 || color.g > 0.04 || color.b > 0.04) {
			color.rgb = get_rgb(1.0, hue);
		}
	} else if (mode == HUE_TEXT) {
		// 31 is max red, so this selects the darkest pixel's colour in the hue.
		color.rgb = get_rgb(1.0, hue);
	} else if (mode == LAND) {
		color.rgb *= get_light_n(art_n);
	} else if (mode == LAND_COLOR) {
		color.rgb = get_rgb(color.r, hue) * get_light_n(art_n);
	} else if (mode == SPECTRAL) {
		alpha = 1.0 - (color.r * 1.5);
		color.rgb = vec3(0.0);
	} else if (mode == SHADOW) {
		alpha = 0.4;
		color.rgb = vec3(0.0);
	} else if (mode == LIGHTS) {
		color.rgb = get_colored_light(hue - 1.0, color.r);
	} else if (mode == EFFECT_HUED) {
		color.rgb = get_rgb(color.g, hue);
	}

	// PORT DEVIATION (GUO): art-derived relief for every other sprite. Upstream
	// only shades LAND and LAND_COLOR, so a static, wall or roof is flat; here
	// the art slope is normalised against the flat value, so a level surface
	// keeps its exact colour and only the slopes change. The sun's specular is
	// additive and relative to the flat value, so a highlight reads on dark
	// walls too (the multiplicative term alone cannot lift them).
	if (art_relief > 0.0 && ui_gump_pass < 0.5 && mode != LAND && mode != LAND_COLOR
			&& mode != LIGHTS && mode != SHADOW && mode != SPECTRAL) {
		float flat_light = max(get_light_n(vec3(0.0, 0.0, 1.0)), 0.05);
		color.rgb *= get_light_n(art_n) / flat_light;

		vec3 half_vector = normalize(normalize(art_light) + vec3(0.0, 0.0, 1.0));
		float spec_flat = pow(max(dot(vec3(0.0, 0.0, 1.0), half_vector), 0.0), 24.0);
		float spec = pow(max(dot(art_n, half_vector), 0.0), 24.0) - spec_flat;
		color.rgb += vec3(max(spec, 0.0) * art_relief * art_specular * 0.9);
	}

	if (water_floor) {
		if (water_model > 0) {
			color.rgb = water_floor_shade(color.rgb, screen_uv * (1.0 / screen_pixel_size));
		}
	} else if (water && water_model > 0) {		color.rgb = water_shade(color.rgb, screen_uv * (1.0 / screen_pixel_size));
		alpha = water_alpha(water_seam_alpha(alpha, screen_uv * (1.0 / screen_pixel_size)),
				screen_uv * (1.0 / screen_pixel_size));
	}

	if (use_trans && circle_of_transparency_radius > 0.0) {
		float ratio = length(screen_uv * (1.0 / screen_pixel_size)
				- circle_of_transparency_center)
				/ circle_of_transparency_radius;

		if (ratio < 0.85) {
			discard;
		}

		if (ratio < 1.0) {
			float t = (ratio - 0.85) / 0.15;
			alpha *= t * t * t;

			if (alpha < 0.02) {
				discard;
			}
		}
	}

	return color * alpha;
}
