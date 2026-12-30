"""What looks at and measures a model, inside Blender: the `modelkit` command runs it, and a script of
one's own can `import modelkit`.

A model is seen as the viewport evaluates it. Everything drawn is drawn in a scene of its own holding
only what is shown, so the lights, scenery, compositor and render settings of the file take no part."""
import colorsys
import fnmatch
import json
import math
import os
import sys
import tempfile

import bpy
import numpy as np
from bpy_extras.object_utils import world_to_camera_view
from mathutils import Matrix, Vector
from mathutils.bvhtree import BVHTree
from PIL import Image, ImageDraw, ImageFont, ImageOps

SOLID = {"MESH", "CURVE", "SURFACE", "FONT", "META", "CURVES"}
CLAY, GROUND = (0.62, 0.6, 0.58), (38, 40, 45)
SIDES = ("front", "front left", "left", "back left", "back", "back right", "right", "front right")


class Refused(Exception):
    """What was asked cannot be done, in words for whoever asked."""


# What is shown

def open_file(path):
    try:
        bpy.ops.wm.open_mainfile(filepath=os.path.abspath(path))
    except RuntimeError as error:
        raise Refused(f"Blender does not open {path}: {str(error).strip()}") from None


def rendered(scene):
    """The objects F12 draws: neither they nor every collection that holds them is off for the render."""
    seen = set()

    def walk(layer):
        if layer.exclude or layer.collection.hide_render:
            return
        seen.update(o for o in layer.collection.objects if not o.hide_render)
        for child in layer.children:
            walk(child)

    for view_layer in scene.view_layers:
        walk(view_layer.layer_collection)
    return seen


def pick(scene, names=()):
    """What renders, or of it what `names` name; an object named by itself is shown even if it is off."""
    def solid(o):
        return o.type in SOLID or o.instance_type == "COLLECTION"

    drawn = rendered(scene)
    if not names:
        found = [o for o in scene.objects if o in drawn and solid(o)]
        if not found:
            raise Refused("nothing in the file renders")
        return found
    found = {}
    for name in names:
        hit = [o for o in scene.objects if solid(o) and fnmatch.fnmatchcase(o.name, name)]
        for collection in scene.collection.children_recursive:
            if fnmatch.fnmatchcase(collection.name, name):
                hit += [o for o in collection.all_objects if o in drawn and solid(o)]
        if not hit:
            have = ", ".join(sorted([o.name for o in drawn if solid(o)] + [c.name for c in scene.collection.children_recursive]))
            raise Refused(f"no object or collection that renders is called {name}. There are: {have[:1500]}")
        found.update((o.name, o) for o in hit)
    return list(found.values())


class Stage:
    """A scene holding only `objects`, and the pictures taken of it.

    They are evaluated once and stand there as plain meshes: a render evaluates its scene again, and a
    sheet is twelve of them, which over a scene of 1,500 objects with modifiers was minutes."""

    def __init__(self, objects, frame):
        self.scene = bpy.data.scenes.new("modelkit")
        self.scene.frame_set(frame)
        for o in objects:
            o.hide_viewport = False
            self.scene.collection.objects.link(o)
        self.layer = self.scene.view_layers[0]
        self.layer.update()
        self.copies, meshes = [], {}
        for instance in self.layer.depsgraph.object_instances:
            shown = instance.object
            if shown.type not in SOLID:
                continue
            if shown.original not in meshes:
                meshes[shown.original] = bpy.data.meshes.new_from_object(shown)
            self.copies.append((shown.original, meshes[shown.original], instance.matrix_world.copy()))
        for o in objects:
            self.scene.collection.objects.unlink(o)
        hues = {o: i * 0.618 % 1 for i, o in enumerate(meshes)}
        for i, (source, mesh, matrix) in enumerate(self.copies):
            if mesh is None:
                continue
            copy = bpy.data.objects.new("modelkit", mesh)
            copy.matrix_world = matrix
            copy.color = (*colorsys.hsv_to_rgb(hues[source], 0.8, 1 - 0.25 * (i % 3)), 1)
            self.scene.collection.objects.link(copy)
        self.camera = bpy.data.objects.new("modelkit", bpy.data.cameras.new("modelkit"))
        self.scene.collection.objects.link(self.camera)
        self.scene.camera = self.camera
        render = self.scene.render
        render.film_transparent, render.resolution_percentage, render.dither_intensity = True, 100, 0
        render.image_settings.file_format, render.image_settings.color_mode = "PNG", "RGBA"
        self.scene.view_settings.view_transform = "Standard"

    def points(self, most=200_000):
        """The vertices of everything shown, in the world, thinned to about `most`."""
        clouds = [placed(mesh, matrix) for _, mesh, matrix in self.copies if mesh is not None and len(mesh.vertices)]
        if not clouds:
            raise Refused("what was asked for has no surface")
        cloud = np.concatenate(clouds)
        return cloud[::max(1, len(cloud) // most)]

    def clay(self):
        self.scene.render.engine = "BLENDER_WORKBENCH"
        self.scene.display.render_aa = "8"
        shading = self.scene.display.shading
        shading.light, shading.color_type, shading.single_color = "STUDIO", "SINGLE", CLAY
        shading.show_cavity, shading.show_specular_highlight, shading.show_shadows = True, False, False

    def flat(self):
        """Each object in one colour of its own and nothing else, so an edge of colour is an outline."""
        self.scene.render.engine = "BLENDER_WORKBENCH"
        self.scene.display.render_aa = "OFF"
        shading = self.scene.display.shading
        shading.light, shading.color_type, shading.show_cavity = "FLAT", "OBJECT", False

    def low_light(self, side):
        """Clay under one light 10 degrees off the plane of the picture, from its right (1) or left (-1):
        a ridge that light from the front hides is a line. Workbench's lights are the viewer's own, read
        from a file and turning with the camera, so this one is written as such a file."""
        self.clay()
        self.scene.display.shading.show_cavity = False
        towards = side * math.cos(math.radians(10)), 0, math.sin(math.radians(10))
        said = ["version 1"] + [f"light_ambient.{axis} 0.05" for axis in "xyz"]
        for i in range(4):
            said += [f"light[{i}].flag {int(i == 0)}", f"light[{i}].smooth 0"]
            said += [f"light[{i}].{key}.{axis} {value}" for key, values in
                     (("col", (1.5,) * 3), ("spec", (0,) * 3), ("vec", towards)) for axis, value in zip("xyz", values)]
        with tempfile.TemporaryDirectory() as folder:
            path = os.path.join(folder, f"modelkit{side}.sl")
            with open(path, "w") as file:
                file.write("\n".join(said) + "\n")
            self.scene.display.shading.studio_light = bpy.context.preferences.studio_lights.load(path, "STUDIO").name

    def picture(self, width, height):
        self.scene.render.resolution_x, self.scene.render.resolution_y = width, height
        handle, path = tempfile.mkstemp(suffix=".png")
        os.close(handle)
        self.scene.render.filepath = path
        try:
            bpy.ops.render.render(scene=self.scene.name, write_still=True)
            with Image.open(path) as image:
                return image.convert("RGBA")
        finally:
            os.unlink(path)


def placed(mesh, matrix):
    at = np.empty(len(mesh.vertices) * 3, np.float32)
    mesh.vertices.foreach_get("co", at)
    matrix = np.array(matrix)
    return at.reshape(-1, 3) @ matrix[:3, :3].T + matrix[:3, 3]


def on_ground(picture):
    ground = Image.new("RGBA", picture.size, (*GROUND, 255))
    ground.alpha_composite(picture)
    return ground.convert("RGB")


def labelled(tile, text):
    draw = ImageDraw.Draw(tile)
    draw.text((8, 5), text, fill=(235, 235, 235), font=ImageFont.load_default(15))
    return tile


def save(image, path):
    image.save(path, **({"quality": 92} if path.lower().endswith((".jpg", ".jpeg")) else {}))


def place(at, size):
    """A point, as finely as something of this size needs."""
    return "(" + ", ".join(f"{v:g}" for v in np.round(at, max(0, 3 - math.floor(math.log10(size)))) + 0.0) + ")"


def count(number, noun):
    return f"{number:,} {noun}" + ("" if number == 1 else "s")


# The sheet

def looking(right, up):
    """The rotation of a camera whose picture has `right` and `up` as its axes."""
    back = np.cross(right, up)
    return np.array([right, up, back]).T


def sheet(objects, out, front=0.0, rest=False, size=460, frame=None):
    if rest:
        for armature in bpy.data.armatures:
            armature.pose_position = "REST"
    stage = Stage(objects, bpy.context.scene.frame_current if frame is None else frame)
    cloud = stage.points()
    turn, up = math.radians(front), np.array([0, 0, 1.0])

    def side(degrees):
        a = turn + math.radians(degrees)
        return looking(np.array([math.cos(a), math.sin(a), 0]), up)

    ahead = side(0)
    around = [(name, side(45 * i)) for i, name in enumerate(SIDES)]
    ends = [("above", looking(ahead[:, 0], -ahead[:, 2])), ("below", looking(ahead[:, 0], ahead[:, 2]))]

    def extent(axes):
        seen = cloud @ axes
        return seen.min(0), seen.max(0)

    spans = [np.subtract(*reversed(extent(axes)))[:2] for _, axes in around]
    wide, high = max(s[0] for s in spans), max(s[1] for s in spans)
    shape = min(1.5, max(0.5, wide / max(high, 1e-9)))
    w, h = (round(size * shape), size) if shape < 1 else (size, round(size / shape))
    w, h = max(w, 150), max(h, 100)
    camera, reach = stage.camera, float(np.linalg.norm(np.ptp(cloud, axis=0))) or 1.0
    camera.data.type, camera.data.clip_start, camera.data.clip_end = "ORTHO", reach * 0.01, reach * 10

    def view(name, axes, span=None):
        low, top = extent(axes)
        across, tall = span or (top - low)[:2]
        # The label's strip is kept clear, so a head is never behind its own name.
        unit = max(across / (w * 0.94), tall / (h * 0.94 - 22))
        middle = (low + top) / 2
        middle[1] += unit * 11
        middle[2] = top[2] + reach
        camera.data.ortho_scale = max(unit * max(w, h), 1e-6)
        camera.matrix_world = Matrix.LocRotScale(Vector(axes @ middle), Matrix(axes.tolist()), None)
        return labelled(on_ground(stage.picture(w, h)), name)

    stage.clay()
    tiles = [view(name, axes, (wide, high)) for name, axes in around] + [view(*end) for end in ends]
    # Both from the picture's right, which is one half of the subject in front and the other behind.
    stage.low_light(1)
    tiles += [view(f"{name}, low light", axes, (wide, high)) for name, axes in (around[0], around[4])]
    whole = Image.new("RGB", (4 * w, 3 * h), GROUND)
    for i, tile in enumerate(tiles):
        whole.paste(tile, (i % 4 * w, i // 4 * h))
    save(whole, out)
    x, y, z = np.ptp(cloud, axis=0)
    names = sorted(o.name for o in objects)
    return (f"{out}: {count(len(names), 'object')} ({', '.join(names[:12])}{', ...' if len(names) > 12 else ''}), "
            f"{x:.4g} along X, {y:.4g} along Y, {z:.4g} high")


# The points of a model that marks name

def marks_in(path):
    with open(path) as file:
        try:
            marks = json.load(file)
        except json.JSONDecodeError as error:
            raise Refused(f"{path} is not JSON: {error}") from None
    shaped = 'each mark is {"at": [x, y, z] or the name of a point of the model, "px": [across, down]}'
    if not isinstance(marks, dict):
        raise Refused(shaped)
    for mark in marks.values():
        try:
            if not isinstance(mark["at"], str):
                mark["at"] = np.array(mark["at"], float).reshape(3)
            mark["px"] = np.array(mark["px"], float).reshape(2)
        except (KeyError, TypeError, ValueError):
            raise Refused(shaped) from None
    return marks


def points(names):
    """Where each named point is in the world, or in words why it is nowhere.

    Evaluated in a scene of their own, as what is drawn is: one hidden in the viewport has no place in the
    file's own scene. That one is gone again after, because `fit` saves the file."""
    asked = {}
    for name in names:
        owner, _, part = (name, "", "") if name in bpy.data.objects else name.rpartition("/")
        asked[name] = bpy.data.objects.get(owner), part
    owners = {o for o, _ in asked.values() if o is not None}
    hidden = {o: o.hide_viewport for o in owners}
    scene = bpy.data.scenes.new("modelkit points")
    try:
        scene.frame_set(bpy.context.scene.frame_current)
        for o in owners:
            o.hide_viewport = False
            scene.collection.objects.link(o)
        layer = scene.view_layers[0]
        layer.update()
        return {name: f"there is no object for {name}" if o is None else point(o.evaluated_get(layer.depsgraph), part)
                for name, (o, part) in asked.items()}
    finally:
        bpy.data.scenes.remove(scene)
        for o, was in hidden.items():
            o.hide_viewport = was


def point(shown, part):
    world = shown.matrix_world
    if part and shown.type == "ARMATURE" and part in shown.pose.bones:
        return np.array(world @ shown.pose.bones[part].head)
    group = shown.vertex_groups.get(part) if part else None
    if part and group is None:
        return f"{shown.name} has no vertex group or bone called {part}"
    if shown.type not in SOLID:
        return np.array(world.translation)
    mesh = shown.to_mesh()
    try:
        at = placed(mesh, world) if mesh is not None else np.empty((0, 3))
        if not len(at):
            return f"{shown.name} has no surface"
        if group is None:
            return (at.min(0) + at.max(0)) / 2
        weights = np.zeros(len(at))
        for i, vertex in enumerate(mesh.vertices):
            for member in vertex.groups:
                if member.group == group.index:
                    weights[i] = member.weight
        return weights @ at / weights.sum() if weights.any() else f"nothing of {shown.name} is in its vertex group {part}"
    finally:
        shown.to_mesh_clear()


# The camera of a picture

def photo_of(path):
    with Image.open(path) as image:
        return ImageOps.exif_transpose(image).convert("RGB")


def fit(marks, photo, name, out):
    from scipy.optimize import least_squares
    from scipy.spatial.transform import Rotation

    if len(marks) < 6:
        raise Refused(f"{count(len(marks), 'mark')} will not settle a camera: give six or more, at different depths")
    names = list(marks)
    named = points([mark["at"] for mark in marks.values() if isinstance(mark["at"], str)])
    nowhere = [where for where in named.values() if isinstance(where, str)]
    if nowhere:
        raise Refused("; ".join(nowhere))
    at = np.array([named[m["at"]] if isinstance(m["at"], str) else m["at"] for m in marks.values()])
    px = np.array([m["px"] for m in marks.values()])
    width, height = photo_of(photo).size
    middle, centre = at.mean(0), np.array([width, height]) / 2
    size = np.sqrt(((at - middle) ** 2).sum(1).mean())
    spread = np.sqrt(((px - px.mean(0)) ** 2).sum(1).mean())
    if size < 1e-9 or spread < 1:
        raise Refused("the marks are all in one place")

    # Turned about the marks' own middle, and everything in units of their size, which keeps the numbers
    # independent of one another: the turn, where that middle is from the camera, the logarithms of how far
    # it is and of the lens in picture widths.
    def off(p):
        from_camera = Rotation.from_rotvec(p[:3]).apply((at - middle) / size) + [p[3], p[4], 0]
        scale = math.exp(p[6]) * width / np.maximum(math.exp(p[5]) - from_camera[:, 2], 1e-3)
        return np.c_[from_camera[:, 0] * scale, -from_camera[:, 1] * scale] + centre - px

    # Far off with a long lens and near with a short one look nearly the same, so the lens leans, by far
    # less than a pixel, on an ordinary one.
    ordinary = math.log(1.5)

    def cost(p):
        return np.r_[off(p).ravel(), 0.01 * (p[6] - ordinary)]

    away = 1.5 * width / spread
    aside = (px.mean(0) - centre) / (1.5 * width) * away
    best = None
    for tilt in (0, 35, -35):
        for around in range(0, 360, 45):
            # Starting from a camera `around` degrees from the front and `tilt` above it, aimed at the marks.
            aimed = Rotation.from_euler("xz", [90 - tilt, around], degrees=True).inv().as_rotvec()
            tried = least_squares(cost, [*aimed, aside[0], -aside[1], math.log(away), ordinary], x_scale=[1, 1, 1, 1, 1, 1, 0.3],
                                  max_nfev=500, xtol=1e-12, ftol=1e-12, gtol=1e-12)
            if best is None or tried.cost < best.cost:
                best = tried
    p, miss = best.x, off(best.x)
    turn = Rotation.from_rotvec(p[:3]).as_matrix()
    where = middle + turn.T @ (np.array([-p[3], -p[4], math.exp(p[5])]) * size)

    scene = bpy.context.scene
    old = bpy.data.objects.get(name)
    if old is not None and old.type != "CAMERA":
        raise Refused(f"{name} is already the name of something that is not a camera")
    camera = old or bpy.data.objects.new(name, bpy.data.cameras.new(name))
    if old is None:
        scene.collection.objects.link(camera)
    camera.parent = None
    camera.constraints.clear()
    data = camera.data
    data.type, data.sensor_fit, data.sensor_width, data.shift_x, data.shift_y = "PERSP", "HORIZONTAL", 36, 0, 0
    data.lens = math.exp(p[6]) * 36
    camera.matrix_world = Matrix.LocRotScale(Vector(where), Matrix(turn.T.tolist()), None)
    write(out)

    length = np.hypot(*miss.T)
    lines = [f"{out}: {name}, a {data.lens:.0f} mm lens; the marks are {math.sqrt((length ** 2).mean()):.1f} px off "
             f"(root mean square) in a picture of {width} x {height}"]
    lines += [f"{names[i]}: {length[i]:.1f} px off, {abs(miss[i][0]):.1f} {'right' if miss[i][0] > 0 else 'left'} and "
              f"{abs(miss[i][1]):.1f} {'low' if miss[i][1] > 0 else 'high'} in the model" for i in np.argsort(-length)]
    flat = np.linalg.svd((at - middle) / size, compute_uv=False)
    if flat[2] < 0.05 * flat[0]:
        lines.append("The marks lie nearly in one plane, which settles the distance and the lens poorly: add one nearer or further.")
    return "\n".join(lines)


def write(path):
    bpy.context.preferences.filepaths.save_version = 0
    bpy.ops.wm.save_as_mainfile(filepath=os.path.abspath(path), compress=True, copy=True)


# The model beside the picture

LENS = ("type", "lens", "sensor_width", "sensor_height", "sensor_fit", "shift_x", "shift_y", "ortho_scale", "clip_start", "clip_end")


def subject(photo, mask, size):
    """Where the picture shows its subject, at `size`, and whether its holes were filled; or in words why
    that is not known. It is never guessed from the model, which would then agree with itself."""
    with Image.open(mask or photo) as image:
        image = ImageOps.exif_transpose(image)
        clear = "A" in image.getbands() or "transparency" in image.info
        cut = image.convert("RGBA").getchannel("A") if clear else None
        if cut is not None and cut.getextrema()[0] > 127:
            cut = None
        if mask:
            whole = photo_of(photo).size
            if abs(image.width / image.height - whole[0] / whole[1]) > 0.01:
                raise Refused(f"{mask} is {image.width} x {image.height} and the picture {whole[0]} x {whole[1]}")
            cut = cut or image.convert("L")
        picture = np.asarray(image.convert("RGB").resize(size)).astype(int)
    if cut is not None:
        found, filled = np.asarray(cut.resize(size)) > 127, False
    else:
        from scipy.ndimage import binary_fill_holes, label
        rim = np.ones(picture.shape[:2], bool)
        rim[3:-3, 3:-3] = False
        plain = np.abs(picture - np.median(picture[rim], axis=0)).max(2) <= 24
        # A figure cut off by the picture's edge leaves part of the rim to itself.
        if plain[rim].mean() < 0.7:
            return "the picture's background is not plain: cut its subject out and give it as --mask", False
        pieces, _ = label(~plain)
        sizes = np.bincount(pieces.ravel())
        sizes[0] = 0
        # What a plain ground encloses may be a white shirt as well as a gap under an arm.
        found, filled = binary_fill_holes((sizes >= 0.01 * sizes.max())[pieces] & ~plain), True
    if not found.any() or found.all():
        return "no subject was found in the " + ("mask" if mask else "picture"), False
    return found, filled


def beyond(one, other):
    """How far `one` reaches outside `other`, in pixels, and where."""
    from scipy.ndimage import distance_transform_edt
    if not (one & ~other).any():
        return 0.0, None
    away = distance_transform_edt(~other) * one
    down, across = np.unravel_index(away.argmax(), away.shape)
    return float(away[down, across]), (across, down)


def against(now, was, old, sign="", more_is_better=False):
    """What a number was in the version before, and which of the two is better, going by them as printed."""
    if was is None:
        return ""
    now, was = round(now, 1), round(was, 1)
    verdict = "the same" if now == was else "better" if (now > was) == more_is_better else "worse"
    return f", {was:.1f}{sign} in {old}: {verdict}"


def edges(flat):
    """Where the colour changes from one pixel to the next."""
    flat = flat.astype(int)
    across = np.abs(np.diff(flat, axis=1)).max(2) > 8
    down = np.abs(np.diff(flat, axis=0)).max(2) > 8
    edge = np.zeros(flat.shape[:2], bool)
    edge[:, 1:] |= across
    edge[:, :-1] |= across
    edge[1:] |= down
    edge[:-1] |= down
    return edge


def compare(names, photo, camera, out, before=None, longest=900, marks=None, mask=None):
    eye = bpy.data.objects.get(camera)
    if eye is None or eye.type != "CAMERA":
        raise Refused(f"there is no camera called {camera}. There are: "
                      + (", ".join(o.name for o in bpy.data.objects if o.type == "CAMERA") or "none"))
    pose = eye.evaluated_get(bpy.context.evaluated_depsgraph_get()).matrix_world.copy()
    lens = {key: getattr(eye.data, key) for key in LENS}
    picture = photo_of(photo)
    full = picture.size
    picture.thumbnail((longest, longest))
    scale = full[0] / picture.width
    shown, filled = subject(photo, mask, picture.size)
    marks = marks_in(marks) if marks else {}
    named = {name: mark for name, mark in marks.items() if isinstance(mark["at"], str)}

    def through():
        """The model in clay and in flat colours, and where the picture then has each mark's point."""
        where = points([mark["at"] for mark in named.values()])
        stage = Stage(pick(bpy.context.scene, names), bpy.context.scene.frame_current)
        for key, value in lens.items():
            setattr(stage.camera.data, key, value)
        stage.camera.matrix_world = pose
        stage.clay()
        clay = on_ground(stage.picture(*picture.size))
        stage.flat()
        flat = np.asarray(stage.picture(*picture.size))
        stage.layer.update()
        seen = {}
        for name, mark in named.items():
            at = where[mark["at"]]
            if not isinstance(at, str):
                x, y, ahead = world_to_camera_view(stage.scene, stage.camera, Vector(at))
                at = np.array([x * full[0], (1 - y) * full[1]]) if ahead > 0 else "behind the camera"
            seen[name] = at
        return clay, flat, seen

    clay, flat, seen = through()
    drawn = np.asarray(picture).copy()
    if not isinstance(shown, str):
        drawn[edges(shown[..., None] * 255)] = (40, 200, 255)
    drawn[edges(flat[..., :3])] = (255, 40, 40)
    drawn = Image.fromarray(drawn)
    pen = ImageDraw.Draw(drawn)
    for name, at in seen.items():
        if not isinstance(at, str):
            meant = marks[name]["px"] / scale
            pen.line([*meant, *(at / scale)], fill=(255, 220, 0), width=2)
            pen.ellipse([*(meant - 3), *(meant + 3)], outline=(255, 220, 0), width=2)
    tiles = [("the picture", picture), ("the model's outlines on it", drawn), ("the model", clay)]
    old, flat_before, seen_before = None, None, {}
    if before:
        old = os.path.basename(before)
        open_file(before)
        try:
            clay_before, flat_before, seen_before = through()
        except Refused as why:
            raise Refused(f"in {old}, {why}") from None
        tiles.append((old, clay_before))
    w, h = picture.size
    whole = Image.new("RGB", (w * len(tiles), h + 26), GROUND)
    for i, (text, tile) in enumerate(tiles):
        whole.paste(tile, (i * w, 26))
        ImageDraw.Draw(whole).text((i * w + 8, 5), text, fill=(235, 235, 235), font=ImageFont.load_default(15))
    save(whole, out)
    return "\n".join([f"{out}: {' | '.join(text for text, _ in tiles)}, through {camera}",
                      told_outline(shown, filled, flat, flat_before, old, scale), *told_marks(marks, seen, seen_before, old)])


def told_outline(shown, filled, flat, flat_before, old, scale):
    """How much of the picture's subject and the model is common to both, and where they are furthest apart."""
    from scipy.ndimage import binary_fill_holes
    if isinstance(shown, str):
        return f"outline: not scored, {shown}"

    def drawn(flat):
        model = flat[..., 3] > 127
        return binary_fill_holes(model) if filled else model

    def shared(model):
        return 100 * (model & shown).sum() / (model | shown).sum()

    model = drawn(flat)
    line = f"outline: {shared(model):.1f}% shared with the picture's"
    line += against(shared(model), None if flat_before is None else shared(drawn(flat_before)), old, "%", more_is_better=True)
    for (far, at), side in ((beyond(model, shown), "outside"), (beyond(shown, model), "short of")):
        if model.any() and far * scale >= 1:
            line += f"; {far * scale:.0f} px {side} it near ({at[0] * scale:.0f}, {at[1] * scale:.0f})"
    return line


def told_marks(marks, seen, seen_before, old):
    """How far each mark's point is from where the picture has it: all of them, then the worst first."""
    def off(places):
        return {name: float(np.hypot(*(at - marks[name]["px"]))) for name, at in places.items() if not isinstance(at, str)}

    now, was = off(seen), off(seen_before)
    both = [name for name in now if name in was or not old]
    lines = []
    if both:
        mean, mean_before = (math.sqrt(sum(of[name] ** 2 for name in both) / len(both)) if of else None for of in (now, was))
        lines.append(f"marks: {mean:.1f} px off (root mean square of {len(both)}){against(mean, mean_before, old)}")
    for name in sorted(now, key=lambda n: (was.get(n, now[n]) - now[n], -now[n])):
        lines.append(f"{name}: {now[name]:.1f} px off{against(now[name], was.get(name), old)}"
                     + (f"; in {old}, {seen_before[name]}" if old and name not in was else ""))
    lines += [f"{name}: {at}" for name, at in seen.items() if isinstance(at, str)]
    return lines + [f"{name}: given as coordinates, which do not move with the model: name the point"
                    for name in marks if name not in seen]


# The checks

class Surface:
    """An object's evaluated mesh in the world, as arrays."""

    def __init__(self, o, graph):
        shown = o.evaluated_get(graph)
        mesh = shown.to_mesh()
        self.name = o.name
        self.empty = mesh is None or not len(mesh.vertices)
        if self.empty:
            return
        self.at = placed(mesh, shown.matrix_world).astype(np.float64)
        self.local = placed(mesh, Matrix())
        self.faces = len(mesh.polygons)
        mesh.calc_loop_triangles()

        def read(items, key, width=1):
            got = np.empty(len(items) * width, np.int32)
            items.foreach_get(key, got)
            return got.reshape(-1, width) if width > 1 else got

        self.triangles = read(mesh.loop_triangles, "vertices", 3)
        self.edges = read(mesh.edges, "vertices", 2)
        self.corner_edge = read(mesh.loops, "edge_index")
        self.corner_vertex = read(mesh.loops, "vertex_index")
        shown.to_mesh_clear()
        self.size = float(np.linalg.norm(np.ptp(self.at, axis=0))) or 1.0
        self.low, self.high = self.at.min(0), self.at.max(0)
        self._tree = None

    def tree(self):
        if self._tree is None:
            self._tree = BVHTree.FromPolygons(self.at.tolist(), self.triangles.tolist(), all_triangles=True)
        return self._tree

    def near(self, vertices):
        return "near " + place(np.median(self.at[np.unique(vertices)], axis=0), self.size)

    def faults(self, dense=1_500_000):
        """What is wrong or worth knowing, each as its kind, how much of it there is, and in words."""
        found = []
        used = np.bincount(self.corner_edge, minlength=len(self.edges))
        forward = np.bincount(self.corner_edge, self.corner_vertex == self.edges[self.corner_edge, 0], len(self.edges))
        turned = (used == 2) & (forward != 1)
        for bad, one, many in ((used == 1, "open edge", "open edges"),
                               (used > 2, "edge shared by more than two faces", "edges shared by more than two faces"),
                               (turned, "edge between faces turned opposite ways", "edges between faces turned opposite ways"),
                               (used == 0, "edge with no face", "edges with no face")):
            if bad.any():
                number = int(bad.sum())
                found.append((many, number, f"{number:,} {one if number == 1 else many} {self.near(self.edges[bad])}"))
        a, b, c = (self.at[self.triangles[:, i]] for i in range(3))
        flat = np.linalg.norm(np.cross(b - a, c - a), axis=1) < 1e-12 * self.size ** 2
        if flat.any():
            number = int(flat.sum())
            found.append(("triangles with no area", number, f"{count(number, 'triangle')} with no area {self.near(self.triangles[flat])}"))
        # Vertices in one place count as one, so a seam that is only not welded is a doubled vertex and no crossing.
        _, welded = np.unique(np.round(self.at / (self.size * 1e-6)).astype(np.int64), axis=0, return_inverse=True)
        welded = welded.reshape(-1)
        doubled = len(self.at) - int(welded.max()) - 1
        if doubled:
            found.append(("doubled vertices", doubled, f"{doubled:,} doubled {'vertex' if doubled == 1 else 'vertices'}"))

        from scipy.sparse import coo_matrix
        from scipy.sparse.csgraph import connected_components
        joined = coo_matrix((np.ones(len(self.edges)), self.edges.T), shape=(len(self.at),) * 2)
        pieces, piece = connected_components(joined, directed=False)
        if pieces > 1:
            found.append(("separate pieces", pieces, f"{pieces:,} separate pieces"))
        if len(self.triangles):
            of, middle = piece[self.triangles[:, 0]], self.at.mean(0)
            volume = np.bincount(of, np.einsum("ij,ij->i", a - middle, np.cross(b - middle, c - middle)), pieces) / 6
            closed = np.ones(pieces, bool)
            closed[piece[self.edges[(used != 2) | turned].ravel()]] = False
            inverted = int((closed & (volume < -1e-9 * self.size ** 3)).sum())
            if inverted:
                found.append(("inside out", inverted, "inside out" if pieces == 1 else f"{count(inverted, 'piece')} inside out"))
        if len(self.triangles) > dense:
            found.append(("not checked against itself", len(self.triangles), f"not checked against itself: {len(self.triangles):,} triangles"))
        else:
            crossing = self.crosses_itself(welded)
            if len(crossing):
                found.append(("crosses itself", len(crossing),
                              f"crosses itself in {count(len(crossing), 'triangle')} {self.near(self.triangles[crossing])}"))
        return [(self.name, *fault) for fault in found]

    def crosses_itself(self, welded, part=60_000):
        """In parts: a tree over itself also gives back every pair of neighbours, millions of them in a dense mesh."""
        corners, hit = welded[self.triangles], []
        points = self.at.tolist()
        for start in range(0, len(self.triangles), part):
            some = self.triangles[start:start + part]
            tree = self.tree() if len(self.triangles) <= part else BVHTree.FromPolygons(points, some.tolist(), all_triangles=True)
            pairs = np.array(tree.overlap(self.tree()), np.int64).reshape(-1, 2)
            pairs[:, 0] += start
            apart = ~(corners[pairs[:, 0]][:, :, None] == corners[pairs[:, 1]][:, None, :]).any((1, 2))
            hit.append(np.unique(pairs[apart]))
        return np.unique(np.concatenate(hit)) if hit else np.empty(0, int)


def surfaces(objects):
    graph = bpy.context.evaluated_depsgraph_get()
    return [s for s in (Surface(o, graph) for o in objects if o.type in SOLID) if not s.empty]


def crossings(parts):
    found = []
    for i, one in enumerate(parts):
        for other in parts[i + 1:]:
            if (one.low > other.high).any() or (other.low > one.high).any():
                continue
            pairs = one.tree().overlap(other.tree())
            if pairs:
                mine = np.unique([p[0] for p in pairs])
                found.append((" x ".join(sorted((one.name, other.name))), "crossing one another", len(mine),
                              f"{count(len(mine), 'triangle')} of {one.name} cross {one.near(one.triangles[mine])}"))
    return found


def shown_and_rendered(scene):
    """Where F12 and the viewport differ, by object: a light that only one of them has changes everything."""
    drawn, said = rendered(scene), []
    for o in scene.objects:
        if o.type not in SOLID and o.type != "LIGHT":
            continue
        seen = any(o.visible_get(view_layer=layer) for layer in scene.view_layers if o.name in layer.objects)
        if o in drawn and not seen:
            said.append((o.name, "rendered but hidden in the viewport", 1, "renders but is hidden in the viewport"))
        elif seen and o not in drawn:
            said.append((o.name, "in the viewport but not rendered", 1, "shows in the viewport but does not render"))
        linked = o.light_linking.receiver_collection if o.type == "LIGHT" else None
        if linked:
            said.append((o.name, "lights that light only some objects", 1, f"lights only what is in {linked.name}"))
    return said


def outside():
    return [(i.name, "pictures outside the file", 1, f"a picture outside the file, at {i.filepath}") for i in bpy.data.images
            if i.source == "FILE" and i.users and not i.packed_file] + \
           [(library.filepath, "other files this one needs", 1, "another .blend this one needs") for library in bpy.data.libraries]


def told(findings, most=40):
    """Object by object while that can be read; past `most` of them, kind by kind with the worst named."""
    objects = {}
    for name, _, _, text in findings:
        objects.setdefault(name, []).append(text)
    if len(objects) <= most:
        return [f"{name}: {', '.join(texts)}" for name, texts in objects.items()]
    kinds = {}
    for name, kind, number, _ in findings:
        kinds.setdefault(kind, []).append((number, name))
    lines = []
    for kind, found in kinds.items():
        found.sort(key=lambda f: -f[0])
        worst = ", ".join(name if found[0][0] == 1 else f"{name} ({number:,})" for number, name in found[:8])
        lines.append(f"{kind}, {len(found):,}: {worst}{', ...' if len(found) > 8 else ''}")
    return [*lines, "Too many to name each: --only takes a part, --all names them all."]


def version(scene):
    """What an earlier version is held against: each object's shape, place and materials."""
    graph, kept = bpy.context.evaluated_depsgraph_get(), {}
    for o in scene.objects:
        surface = Surface(o, graph) if o.type in SOLID else None
        solid = surface is not None and not surface.empty
        kept[o.name] = (surface.at if solid else np.array(o.evaluated_get(graph).matrix_world)[:3].T,
                        surface.size if solid else 1.0, tuple(s.material.name if s.material else "" for s in o.material_slots))
    return kept


def changes(old, new, name):
    said, same = [], 0
    for key in sorted(old.keys() | new.keys()):
        if key not in new:
            said.append((key, f"gone since {name}", 1, f"gone since {name}"))
        elif key not in old:
            said.append((key, f"new since {name}", 1, f"new since {name}"))
        else:
            (was, size, wore), (now, _, wears) = old[key], new[key]
            if was.shape != now.shape:
                said.append((key, f"made again since {name}", 1,
                             f"made again since {name}, {len(was):,} vertices then and {len(now):,} now"))
            elif (moved := np.linalg.norm(was - now, axis=1).max()) > 1e-5 * size:
                said.append((key, f"moved since {name}", float(f"{moved:.3g}"), f"moved up to {moved:.3g} since {name}"))
            elif wore != wears:
                said.append((key, f"in other materials since {name}", 1, f"in other materials since {name}"))
            else:
                same += 1
    return said, f"{same:,} other object{' is' if same == 1 else 's are'} as {'it was' if same == 1 else 'they were'} in {name}"


def mirrored(surface, most=20_000):
    """How far an object's two sides differ: its vertices, reflected about its own X, to its own surface."""
    points = surface.local[::max(1, len(surface.local) // most)] * [-1, 1, 1]
    tree = BVHTree.FromPolygons(surface.local.tolist(), surface.triangles.tolist(), all_triangles=True)
    away = np.array([tree.find_nearest(Vector(p))[3] for p in points])
    worst = points[away.argmax()] * [-1, 1, 1]
    most_off = float(away.max())
    if most_off < 1e-5 * surface.size:
        return f"{surface.name}: its two sides differ by 0 at most"
    return (f"{surface.name}: its two sides differ by {most_off:.3g} at most, near {place(worst, surface.size)} "
            f"of its own axes, and by {away.mean():.2g} on average")


def check(names=(), before=None, mirror=None, everything=False):
    scene = bpy.context.scene
    now = version(scene) if before else None
    chosen = pick(scene, names)
    parts = surfaces(chosen)
    most = float("inf") if everything else 40
    faults = [fault for part in parts for fault in part.faults()]
    clean = len(parts) - len({name for name, *_ in faults})
    unread = [(o.name, "collection instances, not checked", 1, f"an instance of {o.instance_collection.name}, not checked")
              for o in chosen if o.type not in SOLID and o.instance_collection]
    said = told(faults + crossings(parts) + unread + shown_and_rendered(scene) + outside(), most)
    if mirror:
        said += [mirrored(s) for s in surfaces(pick(scene, [mirror]))]
    said.append(f"{len(parts):,} {'mesh' if len(parts) == 1 else 'meshes'} checked, {clean:,} with no fault")
    if before:
        open_file(before)
        changed, rest = changes(version(bpy.context.scene), now, os.path.basename(before))
        said += [*told(changed, most), rest]
    return "\n".join(said)


def main(asked):
    open_file(asked["file"])
    command, only = asked["command"], asked.get("only", [])
    if command == "sheet":
        return sheet(pick(bpy.context.scene, only), asked["out"], asked["front"], asked["rest"], asked["size"])
    if command == "fit":
        return fit(marks_in(asked["marks"]), asked["photo"], asked["camera"], asked["out"])
    if command == "compare":
        return compare(only, asked["photo"], asked["camera"], asked["out"], asked["before"], marks=asked["marks"], mask=asked["mask"])
    return check(only, asked["before"], asked["mirror"], asked["all"])


if __name__ == "__main__":
    given = json.loads(sys.argv[sys.argv.index("--") + 1])
    try:
        answer = {"done": True, "text": main(given)}
    except (Refused, OSError) as refusal:
        answer = {"done": False, "text": str(refusal)}
    with open(given["report"], "w") as file:
        json.dump(answer, file)
