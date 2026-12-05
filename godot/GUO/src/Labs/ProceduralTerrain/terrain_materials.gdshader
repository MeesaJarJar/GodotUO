// GUO L4 procedural terrain material grid probe.
//
// The material block (hash/noise, Surface, surface_at, shade_surface,
// materials) lives in terrain_materials.gdshaderinc so
// procedural_land.gdshader can share it. See README.
//
// Grid mode (single_material < 0): UV covers material_grid cells, row-major.
//   0 grass, 1 dirt, 2 sand, 3 cobblestone, 4 farm rows, 5 rock.
// Single material mode: UV * world_scale + world_offset is the world position.
shader_type canvas_item;
render_mode unshaded;

uniform vec2 material_grid = vec2(3.0, 2.0);
uniform int single_material = -1;

#include "terrain_materials.gdshaderinc"

void fragment()
{
    vec2 uv = UV;
    int id;
    vec2 p;

    if (single_material >= 0)
    {
        id = single_material;
        p = uv * world_scale + world_offset;
    }
    else
    {
        vec2 g = uv * material_grid;
        vec2 cell = floor(g);
        vec2 local = fract(g);
        id = int(cell.x + cell.y * material_grid.x);
        p = (cell + local) * world_scale + world_offset;
    }

    float aa = max(fwidth(p.x), fwidth(p.y));
    Surface s = surface_at(id, p, aa);

    float eps = max(aa * 1.2, 0.0007);
    Surface sx = surface_at(id, p + vec2(eps, 0.0), aa);
    Surface sy = surface_at(id, p + vec2(0.0, eps), aa);
    float gx = clamp((sx.height - s.height) / eps, -10.0, 10.0);
    float gy = clamp((sy.height - s.height) / eps, -10.0, 10.0);
    vec3 n = normalize(vec3(-gx * normal_strength, -gy * normal_strength, 1.0));

    vec3 col = shade_surface(s, n);
    col = max(col * exposure, vec3(0.0));
    col = pow(col, vec3(0.98));
    COLOR = vec4(col, 1.0);
}
