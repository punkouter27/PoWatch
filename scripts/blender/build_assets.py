"""Builds PoWatch's 3D assets headlessly.

    blender -b --factory-startup --python scripts\\blender\\build_assets.py -- [preview-dir]

Writes assets/blender/*.blend (editable sources), wwwroot/models/*.glb (runtime) and, when a
preview folder is given, a PNG render of each. Object and empty names are read by
wwwroot/js/three/diorama.js and companion.js, so keep them when editing.
"""
import math
import os
import sys

import bmesh
import bpy
from mathutils import Matrix, Vector
from mathutils.bvhtree import BVHTree

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), '..', '..'))
BLEND_DIR = os.path.join(ROOT, 'assets', 'blender')
MODEL_DIR = os.path.join(ROOT, 'src', 'PoWatch.Client', 'wwwroot', 'models')
ARGS = sys.argv[sys.argv.index('--') + 1:] if '--' in sys.argv else []
PREVIEW_DIR = ARGS[0] if ARGS else None


# ---------------------------------------------------------------- helpers

def linear(hex_color):
    def channel(c):
        c /= 255.0
        return c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4
    h = hex_color.lstrip('#')
    return tuple(channel(int(h[i:i + 2], 16)) for i in (0, 2, 4))


def material(name, hex_color, rough=0.85, emission=None, strength=0.0):
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    bsdf = mat.node_tree.nodes['Principled BSDF']
    bsdf.inputs['Base Color'].default_value = (*linear(hex_color), 1.0)
    bsdf.inputs['Roughness'].default_value = rough
    if emission:
        bsdf.inputs['Emission Color'].default_value = (*linear(emission), 1.0)
        bsdf.inputs['Emission Strength'].default_value = strength
    mat.diffuse_color = (*linear(hex_color), 1.0)
    return mat


def vertex_color_material(name, attribute, rough=0.55):
    mat = material(name, '#ffffff', rough)
    nodes = mat.node_tree.nodes
    attr = nodes.new('ShaderNodeVertexColor')
    attr.layer_name = attribute
    mat.node_tree.links.new(attr.outputs['Color'], nodes['Principled BSDF'].inputs['Base Color'])
    return mat


def add_object(name, bm, mats, smooth=False):
    mesh = bpy.data.meshes.new(name)
    bm.to_mesh(mesh)
    bm.free()
    for m in mats:
        mesh.materials.append(m)
    for poly in mesh.polygons:
        poly.use_smooth = smooth
    obj = bpy.data.objects.new(name, mesh)
    bpy.context.collection.objects.link(obj)
    return obj


def box(name, center, size, mat, bevel=0.025):
    bm = bmesh.new()
    bmesh.ops.create_cube(bm, size=1.0)
    bmesh.ops.scale(bm, vec=size, verts=bm.verts)
    if bevel:
        bmesh.ops.bevel(bm, geom=list(bm.edges), offset=min(bevel, min(size) * 0.45),
                        segments=2 if bevel >= 0.05 else 1,
                        affect='EDGES', profile=0.5)
    bmesh.ops.translate(bm, vec=center, verts=bm.verts)
    return add_object(name, bm, [mat])


def cylinder(name, center, radius, height, mat, segments=12, top=None, smooth=False, caps=True):
    bm = bmesh.new()
    bmesh.ops.create_cone(bm, cap_ends=caps, segments=segments, radius1=radius,
                          radius2=radius if top is None else top, depth=height)
    bmesh.ops.translate(bm, vec=center, verts=bm.verts)
    return add_object(name, bm, [mat], smooth)


def ico(name, center, radius, mat, subdivisions=1, scale=(1, 1, 1), rotation=None, smooth=False):
    bm = bmesh.new()
    bmesh.ops.create_icosphere(bm, subdivisions=subdivisions, radius=radius)
    bmesh.ops.scale(bm, vec=scale, verts=bm.verts)
    if rotation:
        bmesh.ops.rotate(bm, verts=bm.verts, matrix=rotation)
    bmesh.ops.translate(bm, vec=center, verts=bm.verts)
    return add_object(name, bm, [mat], smooth)


def uv_sphere(name, radius, mat, segments=20, rings=12, scale=(1, 1, 1)):
    bm = bmesh.new()
    bmesh.ops.create_uvsphere(bm, u_segments=segments, v_segments=rings, radius=radius)
    bmesh.ops.scale(bm, vec=scale, verts=bm.verts)
    return add_object(name, bm, [mat], smooth=True)


def join(name, objects):
    bpy.ops.object.select_all(action='DESELECT')
    for o in objects:
        o.select_set(True)
    bpy.context.view_layer.objects.active = objects[0]
    if len(objects) > 1:
        bpy.ops.object.join()
    joined = bpy.context.view_layer.objects.active
    joined.name = name
    joined.data.name = name
    return joined


def empty(name, location):
    obj = bpy.data.objects.new(name, None)
    obj.empty_display_size = 0.2
    obj.location = location
    bpy.context.collection.objects.link(obj)
    return obj


def look_at(obj, target):
    obj.rotation_euler = (Vector(target) - obj.location).to_track_quat('-Z', 'Y').to_euler()


def fresh_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.context.preferences.filepaths.save_version = 0


def save_and_export(stem):
    os.makedirs(BLEND_DIR, exist_ok=True)
    os.makedirs(MODEL_DIR, exist_ok=True)
    bpy.ops.wm.save_as_mainfile(filepath=os.path.join(BLEND_DIR, stem + '.blend'), compress=True)
    out = os.path.join(MODEL_DIR, stem + '.glb')
    bpy.ops.export_scene.gltf(filepath=out, export_format='GLB', export_yup=True, export_apply=True,
                              export_cameras=False, export_lights=False, export_extras=False,
                              export_texcoords=False, export_animations=False,
                              export_vertex_color='MATERIAL')
    print(f'ASSET {out} {os.path.getsize(out)} bytes')


def preview(stem, camera_at, target, lens, sun_energy=2.5, world='#2a3045'):
    scene = bpy.context.scene
    cam = bpy.data.objects.new('PreviewCamera', bpy.data.cameras.new('PreviewCamera'))
    cam.data.lens = lens
    cam.location = camera_at
    scene.collection.objects.link(cam)
    look_at(cam, target)
    scene.camera = cam
    sun = bpy.data.objects.new('PreviewSun', bpy.data.lights.new('PreviewSun', 'SUN'))
    sun.data.energy = sun_energy
    sun.data.color = (1.0, 0.93, 0.85)
    sun.location = (3, -5, 7)
    scene.collection.objects.link(sun)
    look_at(sun, (0, 0, 0))
    bg = bpy.data.worlds.new('PreviewWorld')
    bg.use_nodes = True
    bg.node_tree.nodes['Background'].inputs['Color'].default_value = (*linear(world), 1.0)
    bg.node_tree.nodes['Background'].inputs['Strength'].default_value = 1.0
    scene.world = bg
    if not PREVIEW_DIR:
        return
    scene.render.engine = 'CYCLES'
    scene.cycles.samples = 48
    scene.cycles.use_denoising = True
    scene.render.resolution_x = 800
    scene.render.resolution_y = 600
    scene.view_settings.view_transform = 'Standard'
    scene.render.filepath = os.path.join(PREVIEW_DIR, stem + '-preview.png')
    bpy.ops.render.render(write_still=True)


# ---------------------------------------------------------------- room diorama

def build_room():
    fresh_scene()
    floor_wood = material('FloorWood', '#b98a63')
    floor_line = material('FloorSeam', '#8f6645')
    wall = material('Wall', '#d9d3ea')
    wall_side = material('WallSide', '#c6c0dd')
    trim = material('Trim', '#f4f1fb')
    wood = material('Wood', '#8a5a3c')
    dark = material('DarkMetal', '#3b3f52', 0.5)
    glass = material('WindowGlass', '#9fd0ff', 0.2, emission='#9fd0ff', strength=0.6)
    sofa_mat = material('SofaFabric', '#4f6bd8')
    cushion = material('Cushion', '#f2a65a')
    chair_mat = material('ChairFabric', '#e06c75')
    rug_a = material('RugOuter', '#8b5fbf')
    rug_b = material('RugInner', '#e8c468')
    pot = material('Pot', '#c8643f')
    soil = material('Soil', '#4a3327')
    leaf = material('Leaf', '#3f9b62')
    leaf2 = material('LeafLight', '#6cc07a')
    shade = material('LampShade', '#ffe2a8', 0.7, emission='#ffcf7a', strength=1.2)
    screen = material('Screen', '#22304a', 0.3, emission='#5fa8ff', strength=0.6)
    paper = material('Paper', '#f7f3e8')
    skin = material('Figure', '#ffffff', 0.7)

    # floor slab with plank seams, two walls, skirting
    floor = [box('Floor', (0, 0, -0.12), (6.0, 6.0, 0.24), floor_wood, 0.03)]
    for i in range(-5, 6):
        floor.append(box('seam', (i * 0.5, 0, 0.001), (0.012, 5.96, 0.004), floor_line, 0))
    join('Floor', floor)
    join('WallBack', [box('wb', (0, 3.08, 1.5), (6.0, 0.16, 3.0), wall),
                      box('sk', (0, 2.985, 0.07), (6.0, 0.03, 0.14), trim, 0.005)])
    join('WallLeft', [box('wl', (-3.08, 0.08, 1.5), (0.16, 6.16, 3.0), wall_side),
                      box('sk', (-2.985, 0, 0.07), (0.03, 6.0, 0.14), trim, 0.005)])

    # window: glass, frame and sill on the back wall
    wx, wz, ww, wh = -0.75, 1.75, 1.7, 1.3
    box('Window_Glass', (wx, 2.985, wz), (ww, 0.02, wh), glass, 0)
    frame = []
    for dx in (-ww / 2, 0, ww / 2):
        thick = 0.05 if dx == 0 else 0.1
        frame.append(box('fv', (wx + dx, 2.95, wz), (thick, 0.07, wh + 0.1), trim, 0.01))
    for dz in (-wh / 2, 0, wh / 2):
        thick = 0.05 if dz == 0 else 0.1
        frame.append(box('fh', (wx, 2.945, wz + dz), (ww + 0.1, 0.07, thick), trim, 0.01))
    frame.append(box('sill', (wx, 2.9, wz - wh / 2 - 0.08), (ww + 0.3, 0.2, 0.07), trim, 0.015))
    join('Window_Frame', frame)

    # picture on the left wall
    join('Picture', [box('pf', (-2.97, 0.1, 1.95), (0.05, 1.0, 0.72), wood, 0.012),
                     box('pp', (-2.94, 0.1, 1.95), (0.01, 0.86, 0.58), paper, 0),
                     ico('sun', (-2.93, -0.08, 2.03), 0.12, cushion, 2, (0.1, 1, 1)),
                     ico('hill', (-2.93, 0.25, 1.73), 0.26, leaf, 2, (0.06, 1.2, 0.55))])

    # desk with laptop and mug
    desk = [box('top', (1.45, 2.5, 0.92), (1.8, 0.8, 0.09), wood, 0.02)]
    for x in (0.62, 2.28):
        for y in (2.18, 2.82):
            desk.append(box('leg', (x, y, 0.44), (0.08, 0.08, 0.88), dark, 0.01))
    desk.append(box('drawer', (1.95, 2.5, 0.74), (0.55, 0.7, 0.26), wood, 0.015))
    desk.append(box('knob', (1.95, 2.13, 0.74), (0.14, 0.04, 0.04), trim, 0.008))
    desk.append(box('base', (1.35, 2.38, 0.99), (0.62, 0.42, 0.035), dark, 0.008))
    desk.append(box('lid', (1.35, 2.61, 1.2), (0.62, 0.035, 0.4), dark, 0.008))
    desk.append(box('scr', (1.35, 2.59, 1.2), (0.55, 0.006, 0.33), screen, 0))
    desk.append(cylinder('mug', (0.82, 2.38, 1.05), 0.07, 0.16, chair_mat, 12))
    desk.append(box('book', (2.1, 2.45, 1.0), (0.3, 0.4, 0.06), cushion, 0.008))
    join('Desk', desk)

    # chair in front of the desk
    chair = [box('seat', (1.4, 1.55, 0.55), (0.66, 0.62, 0.12), chair_mat, 0.04),
             box('back', (1.4, 1.27, 1.0), (0.62, 0.1, 0.62), chair_mat, 0.045),
             box('post', (1.4, 1.27, 0.66), (0.1, 0.06, 0.2), dark, 0.01),
             cylinder('stem', (1.4, 1.55, 0.3), 0.05, 0.4, dark, 8)]
    for a in range(5):
        ang = a * math.tau / 5
        leg = box('spoke', (0, 0, 0), (0.34, 0.06, 0.05), dark, 0.008)
        leg.data.transform(Matrix.Translation((0.17, 0, 0)))
        leg.location = (1.4, 1.55, 0.11)
        leg.rotation_euler = (0, 0, ang)
        chair.append(leg)
        chair.append(ico('wheel', (1.4 + 0.33 * math.cos(ang), 1.55 + 0.33 * math.sin(ang), 0.05),
                         0.05, dark, 1))
    bpy.ops.object.select_all(action='DESELECT')
    for o in chair:
        o.select_set(True)
    bpy.context.view_layer.objects.active = chair[0]
    bpy.ops.object.transform_apply(location=True, rotation=True, scale=True)
    join('Chair', chair)

    # sofa against the left wall
    sofa = [box('base', (-2.35, -0.4, 0.27), (1.05, 2.5, 0.34), sofa_mat, 0.07),
            box('back', (-2.8, -0.4, 0.75), (0.3, 2.5, 0.8), sofa_mat, 0.11),
            box('armA', (-2.32, 0.95, 0.55), (1.1, 0.26, 0.5), sofa_mat, 0.1),
            box('armB', (-2.32, -1.75, 0.55), (1.1, 0.26, 0.5), sofa_mat, 0.1),
            box('seatA', (-2.24, 0.2, 0.52), (0.82, 1.17, 0.2), sofa_mat, 0.08),
            box('seatB', (-2.24, -1.0, 0.52), (0.82, 1.17, 0.2), sofa_mat, 0.08),
            box('pillowA', (-2.55, 0.55, 0.84), (0.22, 0.5, 0.45), cushion, 0.1),
            box('pillowB', (-2.55, -1.35, 0.84), (0.22, 0.5, 0.45), paper, 0.1)]
    for x in (-2.78, -1.9):
        for y in (-1.7, 0.9):
            sofa.append(cylinder('foot', (x, y, 0.05), 0.05, 0.12, wood, 8))
    join('Sofa', sofa)

    # rug
    join('Rug', [box('r1', (-0.05, -0.35, 0.012), (2.7, 2.2, 0.024), rug_a, 0.01),
                 box('r2', (-0.05, -0.35, 0.022), (2.25, 1.75, 0.016), rug_b, 0.006),
                 box('r3', (-0.05, -0.35, 0.029), (1.75, 1.25, 0.012), rug_a, 0.004)])

    # plant in the back-left corner
    plant = [cylinder('pot', (-2.4, 2.38, 0.28), 0.24, 0.56, pot, 10, top=0.33),
             cylinder('soil', (-2.4, 2.38, 0.55), 0.29, 0.04, soil, 10),
             cylinder('trunk', (-2.4, 2.38, 0.9), 0.035, 0.75, wood, 6)]
    for i in range(16):
        ang = i * 2.39996
        tier = i / 16
        reach = 0.34 - tier * 0.18
        pos = (-2.4 + math.cos(ang) * reach, 2.38 + math.sin(ang) * reach, 0.85 + tier * 0.95)
        tilt = Matrix.Rotation(ang, 4, 'Z') @ Matrix.Rotation(0.45 - tier, 4, 'Y')
        plant.append(ico('leaf', pos, 0.24, leaf if i % 2 else leaf2, 2, (1.0, 0.55, 0.14), tilt, smooth=True))
    join('Plant', plant)

    # floor lamp beside the sofa; the shade is its own object so the app can light it
    join('Lamp', [cylinder('base', (-2.5, -2.4, 0.03), 0.28, 0.06, dark, 14),
                  cylinder('pole', (-2.5, -2.4, 0.9), 0.03, 1.76, dark, 8),
                  ico('bulb', (-2.5, -2.4, 1.78), 0.09, shade, 2)])
    cylinder('Lamp_Shade', (-2.5, -2.4, 1.88), 0.38, 0.42, shade, 16, top=0.22, caps=False)

    # a little person: the app instances it wherever people are (drawn only when needed)
    body = [cylinder('torso', (0, 0, 0.45), 0.19, 0.4, skin, 12, top=0.15, smooth=True),
            ico('hips', (0, 0, 0.26), 0.19, skin, 3, (1, 1, 0.7), smooth=True),
            ico('shoulders', (0, 0, 0.65), 0.15, skin, 3, (1, 1, 0.75), smooth=True),
            ico('head', (0, 0, 0.93), 0.17, skin, 3, smooth=True),
            cylinder('legL', (-0.085, 0, 0.11), 0.065, 0.22, skin, 8, smooth=True),
            cylinder('legR', (0.085, 0, 0.11), 0.065, 0.22, skin, 8, smooth=True),
            ico('eyeL', (-0.06, -0.155, 0.95), 0.026, dark, 1),
            ico('eyeR', (0.06, -0.155, 0.95), 0.026, dark, 1)]
    figure = join('Figure', body)

    empty('Light_Lamp', (-2.45, -2.35, 1.8))
    empty('Light_Window', (wx, 3.0, wz))
    empty('Window_Min', (wx - ww / 2, 3.0, wz - wh / 2))
    empty('Window_Max', (wx + ww / 2, 3.0, wz + wh / 2))
    empty('Light_Presence', (0.0, -0.2, 1.6))
    for i, spot in enumerate([(1.4, 1.5, 0.5), (-2.15, 0.2, 0.55), (0.35, -0.5, 0.04),
                              (-0.8, 2.0, 0.0), (-2.15, -1.0, 0.55), (1.9, -1.2, 0.0)], 1):
        empty(f'Figure_{i}', spot)

    figure.hide_render = True
    preview('diorama', (7.4, -7.8, 6.4), (-0.3, 0.3, 0.9), 50)
    figure.hide_render = False
    save_and_export('room-diorama')


# ---------------------------------------------------------------- companion

EAR_DIRS = [Vector((-0.56, 0.02, 0.83)).normalized(), Vector((0.56, 0.02, 0.83)).normalized()]


def pull_toward(d, e, amount=0.38, width=0.45):
    """Moves direction d toward e so the ears get more vertices."""
    a = d.angle(e)
    if a < 1e-4 or a > 2.5:
        return d
    a_new = a - amount * a * math.exp(-(a / width) ** 2)
    axis = e.cross(d).normalized()
    return Matrix.Rotation(a_new, 3, axis) @ e


def blob_point(d):
    for e in EAR_DIRS:
        d = pull_toward(d, e)
    pear = 1.0 - 0.13 * d.z
    p = Vector((d.x * 1.04 * pear, d.y * 0.93 * pear, d.z * 0.88))
    ear_amount = 0.0
    for e in EAR_DIRS:
        bump = math.exp(-(d.angle(e) / 0.25) ** 2.8)
        side = 1.0 if e.x > 0 else -1.0
        p += Vector((e.x * 0.9 + side * 0.18 * bump, e.y, e.z)) * (0.5 * bump)
        ear_amount = max(ear_amount, bump)
    if p.z < -0.6:
        p.z = -0.6 + (p.z + 0.6) * 0.22
    return p, ear_amount


def tube(name, points, radius, mat, segments=6):
    bm = bmesh.new()
    rings = []
    for i, p in enumerate(points):
        tangent = (points[min(i + 1, len(points) - 1)] - points[max(i - 1, 0)]).normalized()
        side = tangent.orthogonal().normalized()
        up = tangent.cross(side)
        taper = 1.0 if 0 < i < len(points) - 1 else 0.55
        rings.append([bm.verts.new(p + (side * math.cos(k * math.tau / segments) +
                                        up * math.sin(k * math.tau / segments)) * radius * taper)
                      for k in range(segments)])
    for a, b in zip(rings, rings[1:]):
        for k in range(segments):
            bm.faces.new((a[k], a[(k + 1) % segments], b[(k + 1) % segments], b[k]))
    bm.faces.new(list(reversed(rings[0])))
    bm.faces.new(rings[-1])
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return add_object(name, bm, [mat], smooth=True)


def build_companion():
    fresh_scene()
    body_mat = vertex_color_material('Fur', 'Col')
    eye_mat = material('Eye', '#1c1830', 0.15)
    glint_mat = material('Glint', '#ffffff', 0.3, emission='#ffffff', strength=0.6)
    cheek_mat = material('Cheek', '#ff8fb1', 0.6)
    mouth_mat = material('Mouth', '#4a2744', 0.5)
    foot_mat = material('Foot', '#9d88ea', 0.6)

    bm = bmesh.new()
    bmesh.ops.create_icosphere(bm, subdivisions=5, radius=1.0)
    layer = bm.verts.layers.float_color.new('Col')  # before any BMVert is held: adding it moves them
    colors = {}
    body_c, belly_c, ear_c = linear('#b3a0ff'), linear('#f1ecff'), linear('#ff9cc6')
    top_c = linear('#8f7af0')
    for v in bm.verts:
        d = v.co.normalized()
        p, ear = blob_point(d)
        belly = max(0.0, 1.0 - (Vector((d.x * 1.15, d.z + 0.45)).length / 0.62)) if d.y < 0 else 0.0
        t = min(1.0, belly * 2.2)
        c = [body_c[i] * (1 - t) + belly_c[i] * t for i in range(3)]
        crown = max(0.0, min(1.0, (d.z - 0.45) * 1.6)) * (0.4 + 0.6 * ear)
        c = [c[i] * (1 - crown) + top_c[i] * crown for i in range(3)]
        inner = max(0.0, min(1.0, (ear - 0.42) * 3.0)) * max(0.0, min(1.0, (-d.y - 0.02) * 9.0))
        c = [c[i] * (1 - inner) + ear_c[i] * inner for i in range(3)]
        v.co = p
        colors[v] = (*c, 1.0)
    for _ in range(3):
        bmesh.ops.smooth_vert(bm, verts=bm.verts, factor=0.35, use_axis_x=True, use_axis_y=True, use_axis_z=True)
    bm.verts.ensure_lookup_table()
    lowest = min(v.co.z for v in bm.verts)
    bmesh.ops.translate(bm, vec=(0, 0, -lowest), verts=bm.verts)
    bm.normal_update()
    tree = BVHTree.FromBMesh(bm)
    for v in bm.verts:
        v[layer] = colors[v]
    body = add_object('Body', bm, [body_mat], smooth=True)
    body.data.color_attributes.active_color_name = 'Col'

    centre = Vector((0, 0, -lowest))

    def surface(x, z, inset=0.0):
        """The body's front surface at (x, z) above the centre, with its outward normal."""
        hit, normal, _, _ = tree.ray_cast(Vector((x, -3.0, centre.z + z)), Vector((0, 1, 0)))
        return hit - normal * inset, normal

    def facing(obj, point, normal):
        obj.location = point
        obj.rotation_euler = normal.to_track_quat('-Y', 'Z').to_euler()

    for side, sx in (('L', -1), ('R', 1)):
        point, normal = surface(sx * 0.33, 0.1, 0.02)
        eye = uv_sphere(f'Eye_{side}', 1.0, eye_mat, scale=(0.115, 0.07, 0.15))
        facing(eye, point, normal)
        glint = uv_sphere(f'Glint_{side}', 0.033, glint_mat, 10, 8)
        glint.location = point + normal * 0.072 + Vector((0.035, 0, 0.055))
        arc = [surface(sx * 0.33 + math.cos(a) * 0.12, 0.1 + math.sin(a) * 0.075, -0.012)[0]
               for a in (math.radians(200 + i * 14) for i in range(11))]
        tube(f'Lid_{side}', arc, 0.022, mouth_mat)
        point, normal = surface(sx * 0.55, -0.1, 0.012)
        cheek = uv_sphere(f'Cheek_{side}', 1.0, cheek_mat, 14, 8, scale=(0.11, 0.028, 0.065))
        facing(cheek, point, normal)
        foot = uv_sphere(f'Foot_{side}', 1.0, foot_mat, 16, 10, scale=(0.22, 0.28, 0.12))
        foot.location = (sx * 0.42, -0.58, 0.1)

    mouth = [surface(x, -0.1 - math.cos(x / 0.11 * math.pi / 2) * 0.05, -0.01)[0]
             for x in (-0.11 + i * 0.022 for i in range(11))]
    tube('Mouth', mouth, 0.017, mouth_mat)

    bpy.ops.object.select_all(action='SELECT')
    bpy.ops.object.transform_apply(location=True, rotation=True, scale=True)
    for name in ('Lid_L', 'Lid_R'):
        bpy.data.objects[name].hide_render = True
    ground = box('Ground', (0, 0, -0.1), (30, 30, 0.2), material('PreviewGround', '#3a4160'), 0)
    preview('companion', (1.4, -5.2, 2.3), (0, 0, 0.95), 60, sun_energy=2.6)
    bpy.data.objects.remove(ground)
    for o in [o for o in bpy.data.objects if o.name.startswith('Preview')]:
        o.select_set(False)
    save_and_export('companion')


build_room()
build_companion()
