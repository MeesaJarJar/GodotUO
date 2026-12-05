// GUO L4: procedural land material on the canvas chunk-mesh path.
//
// The chunk mesh carries a material id in CUSTOM0.w and four neighbour
// material ids in CUSTOM1 (MeshLayer.MeshQuad.MaterialId/NeighborMaterials).
// 255 means native/void. Every other id evaluates the texture-free material
// block in world space and keeps the native land texture's alpha, so the
// isometric diamond is preserved byte for byte. No land geometry or UV is
// changed.
//
// world_px is the canvas vertex position in map pixels. world_scale converts
// it to metres (0.034 puts one 44 px UO land tile at about 1.5 m).
shader_type canvas_item;
render_mode unshaded;

#include "terrain_materials.gdshaderinc"
#include "res://src/Render/shaders/uo_hue_core.gdshaderinc"

// CUSTOM0.w: bits 0..3 are the material id (0..5), bit 4 marks stretched
// land, and 255 is the native texture. A loose flat tile has no CUSTOM0, so
// its per-material material sets forced_material instead.
varying float land_material;
// The vertex position in land-map pixels.
varying vec2 world_px;
// CUSTOM1 packs (x+1|x-1<<8, y+1|y-1<<8) neighbour ids in .xy and the 0..1
// tile UV in .zw. Land art UV is an atlas subrect and canvas_item cannot read
// CUSTOM2, so the edge band uses this local coordinate.
varying vec4 neighbor_materials;

// Loose flat land (LandView.DrawFlat) is a canvas rect, not a mesh, so the
// per-class material forces the id. The grid/mesh path leaves it at -1.
uniform int forced_material = -1;
uniform bool forced_stretched = false;
// Paint flat red, stretched blue, native magenta; alpha is still the art's.
uniform bool debug_materials = false;
// PBR debug view: 0 normal shading, 1 normal, 2 height, 3 AO, 4 roughness,
// 5 specular/f0. Used by the PBR sheet; gameplay leaves it 0.
uniform int debug_view = 0;
// Soft material transitions across diamond edges.
uniform bool transitions_enabled = true;
uniform float transition_band = 0.18;
uniform float transition_warp = 0.04;
// Main land meshes use tile-space coordinates (CUSTOM1.zw * world_scale,
// metres per tile). Loose flat sprites have no CUSTOM1 and keep the old
// pixel-space domain with sprite_world_scale (metres per canvas pixel).
uniform bool tile_space = true;
uniform float sprite_world_scale = 0.034;

void vertex() {
	// COLOR is still the untouched vertex colour here; by fragment() the
	// texture has already been multiplied in. See uo_hue_core's header.
	packed_hue = COLOR;

	land_material = CUSTOM0.w;
	world_px = VERTEX;
	land_normal = CUSTOM0.xyz;

	// A loose sprite has no CUSTOM1; never let a stale/default neighbour
	// vector reach the transition path.
	if (forced_material >= 0) {
		neighbor_materials = vec4(255.0, 255.0, 0.5, 0.5);
	} else {
		neighbor_materials = CUSTOM1;
	}
}

// One procedural material at world position p. The normal uses the same
// finite difference as the grid probe; the material block is unchanged.
vec3 shade_procedural(int mid, vec2 p, float aa) {
	Surface s = surface_at(mid, p, aa);
	float eps = max(aa * 1.2, 0.0007);
	Surface sx = surface_at(mid, p + vec2(eps, 0.0), aa);
	Surface sy = surface_at(mid, p + vec2(0.0, eps), aa);
	float gx = clamp((sx.height - s.height) / eps, -10.0, 10.0);
	float gy = clamp((sy.height - s.height) / eps, -10.0, 10.0);

	// Height-based cavity AO: a point lower than its neighbours darkens.
	float curvature = (sx.height + sy.height - 2.0 * s.height) / eps;
	float cavity = clamp(-curvature * 0.015 * height_strength, 0.0, 0.55);
	s.ao *= 1.0 - cavity;

	vec3 detail_n = normalize(vec3(-gx * normal_strength, -gy * normal_strength, 1.0));
	// The land quad's own normal carries the terrain angle. Flat land
	// (0,0,1) stays close to the old detail-only look; slopes tilt the
	// lighting. Loose sprites have no usable CUSTOM0 normal.
	vec3 n = tile_space
		? normalize(land_normal * 0.65 + detail_n * 0.55)
		: detail_n;

	vec3 col = shade_surface(s, n);

	// Light-only game mix: get_light() is the land normal/terrain-shadow
	// scalar, normalised so flat land is 1.0. The full day/night ambient is a
	// separate screen target and is not readable here; game_light_mix defaults
	// to 0 and is opt-in.
	if (tile_space && game_light_mix > 0.0) {
		float gameLight = get_light() / 0.85355339;
		col *= mix(1.0, gameLight, clamp(game_light_mix, 0.0, 1.0));
	}

	col = max(col * exposure, vec3(0.0));
	return pow(col, vec3(0.98));
}

// Keeps the two strongest transition neighbours. A diamond has at most two
// active edge bands at a point, so current + two neighbours is three material
// evaluations, never five.
void add_transition_candidate(inout int bestId, inout float bestWeight,
		inout int secondId, inout float secondWeight, int candidateId,
		float weight) {
	if (weight <= 0.01 || candidateId < 0 || candidateId > 5) {
		return;
	}

	if (candidateId == bestId) {
		bestWeight = max(bestWeight, weight);
		return;
	}

	if (candidateId == secondId) {
		secondWeight = max(secondWeight, weight);
		return;
	}

	if (weight > bestWeight) {
		secondId = bestId;
		secondWeight = bestWeight;
		bestId = candidateId;
		bestWeight = weight;
	} else if (weight > secondWeight) {
		secondId = candidateId;
		secondWeight = weight;
	}
}

// PBR debug visualisation for the sheet. Normal/height/AO/roughness/specular
// values, not the lit colour.
vec3 procedural_debug(int mid, vec2 p, float aa, int view) {
	Surface s = surface_at(mid, p, aa);
	float eps = max(aa * 1.2, 0.0007);
	Surface sx = surface_at(mid, p + vec2(eps, 0.0), aa);
	Surface sy = surface_at(mid, p + vec2(0.0, eps), aa);
	float gx = clamp((sx.height - s.height) / eps, -10.0, 10.0);
	float gy = clamp((sy.height - s.height) / eps, -10.0, 10.0);
	float curvature = (sx.height + sy.height - 2.0 * s.height) / eps;
	float cavity = clamp(-curvature * 0.015 * height_strength, 0.0, 0.55);
	s.ao *= 1.0 - cavity;

	vec3 detail_n = normalize(vec3(-gx * normal_strength, -gy * normal_strength, 1.0));
	vec3 n = tile_space
		? normalize(land_normal * 0.65 + detail_n * 0.55)
		: detail_n;

	if (view == 1) {
		return n * 0.5 + vec3(0.5);
	}
	if (view == 2) {
		return vec3(clamp(s.height * 4.0, 0.0, 1.0));
	}
	if (view == 3) {
		return vec3(clamp(s.ao, 0.0, 1.0));
	}
	if (view == 4) {
		return vec3(clamp(s.roughness * roughness_scale, 0.0, 1.0));
	}
	if (view == 5) {
		return vec3(clamp((s.f0 + s.spec * 0.06) * specular_scale * 8.0,
			0.0, 1.0));
	}
	return vec3(1.0, 0.0, 1.0);
}

void fragment() {
	vec4 texel = texture(TEXTURE, UV);

	int raw = int(round(land_material));
	bool native = raw >= 255;
	int id = raw & 15;
	bool stretched = (raw & 16) != 0;

	if (forced_material >= 0) {
		if (forced_material >= 255) {
			native = true;
		} else {
			native = false;
			id = forced_material;
			stretched = forced_stretched;
		}
	}

	vec2 tile_uv = neighbor_materials.zw;
	vec2 local_uv = fract(tile_uv);
	bool pattern_tile_space = tile_space && forced_material < 0;
	vec2 p = pattern_tile_space
		? tile_uv * world_scale + world_offset
		: world_px * sprite_world_scale + world_offset;
	float aa = max(fwidth(p.x), fwidth(p.y));

	if (debug_view > 0 && !native) {
		COLOR = vec4(procedural_debug(id, p, aa, debug_view), texel.a);
	} else if (debug_materials) {
		vec3 tint = vec3(1.0, 0.22, 0.10); // flat land
		if (native) {
			tint = vec3(1.0, 0.0, 1.0); // native
		} else if (stretched) {
			tint = vec3(0.15, 0.35, 1.0); // stretched land
		}
		COLOR = vec4(tint, texel.a);
	} else if (native) {
		// Native art keeps the ordinary hue/light path (hues, water, land light).
		COLOR = uo_shade(texel, SCREEN_UV, SCREEN_PIXEL_SIZE);
	} else {
		vec3 col = shade_procedural(id, p, aa);

		if (transitions_enabled && pattern_tile_space) {
			float band = clamp(transition_band, 0.001, 0.35);
			float warp = clamp(transition_warp, 0.0, 0.15);

			float u = local_uv.x;
			float v = local_uv.y;
			float d0 = 1.5 - (u + v);
			float d1 = (u + v) - 0.5;
			float d2 = 0.5 - (v - u);
			float d3 = 0.5 - (u - v);
			float closest = min(min(d0, d1), min(d2, d3));

			// Most pixels are nowhere near an edge. Skip the noise and all
			// four smoothsteps unless the warp could reach the band.
			if (closest <= band + warp + 0.01) {
				// World-space, not UV, so both sides of a shared edge warp the
				// same way and meet at the same 50/50 mix.
				float w = (fbm_aa(p, 2.0, 3, aa) - 0.5) * warp;

				float bxp = 1.0 - smoothstep(0.0, band, max(d0 + w, 0.0));
				float bxm = 1.0 - smoothstep(0.0, band, max(d1 + w, 0.0));
				float byp = 1.0 - smoothstep(0.0, band, max(d2 + w, 0.0));
				float bym = 1.0 - smoothstep(0.0, band, max(d3 + w, 0.0));

				int bestId = -1;
				float bestWeight = 0.0;
				int secondId = -1;
				float secondWeight = 0.0;

				float packedX = round(neighbor_materials.x);
				float packedY = round(neighbor_materials.y);
				int nxp = int(packedX) & 255;
				int nxm = (int(packedX) >> 8) & 255;
				int nyp = int(packedY) & 255;
				int nym = (int(packedY) >> 8) & 255;

				if (nxp < 255) {
					add_transition_candidate(bestId, bestWeight, secondId, secondWeight,
						nxp & 15, bxp);
				}
				if (nxm < 255) {
					add_transition_candidate(bestId, bestWeight, secondId, secondWeight,
						nxm & 15, bxm);
				}
				if (nyp < 255) {
					add_transition_candidate(bestId, bestWeight, secondId, secondWeight,
						nyp & 15, byp);
				}
				if (nym < 255) {
					add_transition_candidate(bestId, bestWeight, secondId, secondWeight,
						nym & 15, bym);
				}

				// Same material on both sides of an edge: the blend is a no-op.
				if (bestId == id) {
					bestId = secondId;
					bestWeight = secondWeight;
					secondId = -1;
					secondWeight = 0.0;
				}
				if (secondId == id) {
					secondId = -1;
					secondWeight = 0.0;
				}

				if (bestId >= 0) {
					float total = 1.0 + bestWeight;
					col += shade_procedural(bestId, p, aa) * bestWeight;
					if (secondId >= 0) {
						col += shade_procedural(secondId, p, aa) * secondWeight;
						total += secondWeight;
					}
					col /= total;
				}
			}
		}

		// The texture contributes only its alpha here: the diamond survives.
		COLOR = vec4(col, texel.a);
	}
}
