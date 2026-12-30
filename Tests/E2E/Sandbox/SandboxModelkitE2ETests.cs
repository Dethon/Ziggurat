using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.Sandbox;

// The kit the blender-modeling skill looks at, measures and packs a model with
// (McpServerSandbox/modelkit), as a command's user runs it. Each test makes a small .blend whose faults
// and shape are known, because a check that finds nothing reads exactly like one that did not look.
[Trait("Category", "E2E")]
[Collection(SandboxE2ECollection.Name)]
public class SandboxModelkitE2ETests(SandboxE2EFixture fixture) : IAsyncLifetime
{
    private readonly string _work = $"modelkit-{Guid.NewGuid():N}";

    private string InTheContainer => $"{SandboxE2EFixture.ContainerWorkspace}/{_work}";

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        var work = Path.Combine(fixture.WorkspaceOnHost, _work);
        if (fixture.Available && Directory.Exists(work))
        {
            Directory.Delete(work, recursive: true);
        }

        return Task.CompletedTask;
    }

    // A tall post with a small ball on its left: eight sides, above, below and two under a low light, each
    // labelled. The ball is the subject's left, +X, so it is at the right of the front view and hidden from
    // neither; alone, the ball fills the sheet the post filled.
    [SkippableFact]
    public async Task ASheet_ShowsThePartFromEverySide_AndAloneWhenItIsNamed()
    {
        var result = await RunAsync("""
            import bpy, os
            bpy.ops.wm.read_factory_settings(use_empty=True)
            bpy.ops.mesh.primitive_cube_add(size=1, location=(0, 0, 1)); post = bpy.context.object
            post.name = 'Post'; post.scale = (.4, .4, 2)
            bpy.ops.mesh.primitive_uv_sphere_add(radius=.2, location=(.6, 0, 1)); bpy.context.object.name = 'Ball'
            bpy.ops.mesh.primitive_plane_add(size=50); bpy.context.object.name = 'Scenery'
            bpy.ops.wm.save_as_mainfile(filepath=os.path.abspath('post.blend'))
            """,
            """
            modelkit sheet post.blend -o both.png --only Post Ball --size 200
            modelkit sheet post.blend -o ball.png --only 'Bal*' --size 200
            python3 - <<'PY'
            from PIL import Image
            import numpy as np
            def clay(path, row, column):
                sheet = Image.open(path).convert('L'); w, h = sheet.width // 4, sheet.height // 3
                tile = np.asarray(sheet.crop((column * w, row * h, (column + 1) * w, (row + 1) * h)))[30:]
                return tile > 70
            front, back = clay('both.png', 0, 0), clay('both.png', 1, 0)
            def side(tile):
                drawn = np.flatnonzero(tile.any(0)); tall = tile.sum(0)  # the post is the taller
                return 'right' if tall[drawn[0] + 2] > tall[drawn[-1] - 2] else 'left'
            print('ball at the', side(front), 'of the front and the', side(back), 'of the back')
            print('every tile drawn', all(clay('both.png', r, c).any() for r in range(3) for c in range(4)))
            print('alone it is larger', clay('ball.png', 0, 0).mean() > 2 * (clay('both.png', 0, 0).mean() - .3))
            PY
            modelkit sheet post.blend -o none.png --only Hat; echo "unknown part ended $?"
            """);

        result.ShouldContain("both.png: 2 objects");
        result.ShouldContain("ball at the right of the front and the left of the back\nevery tile drawn True\nalone it is larger True\n");
        result.ShouldContain("unknown part ended 1");
    }

    // Every fault is planted in a mesh of its own, beside one that has none, and each is named with the
    // mesh it is in. The light is the one a person met: on in F12 and off in the viewport.
    [SkippableFact]
    public async Task ACheck_NamesEachFaultAndTheMeshItIsIn()
    {
        var result = await RunAsync("""
            import bpy, bmesh, os
            bpy.ops.wm.read_factory_settings(use_empty=True)
            def ball(name, x):
                bpy.ops.mesh.primitive_ico_sphere_add(subdivisions=3, radius=.4, location=(x, 0, 0))
                bpy.context.object.name = name; return bpy.context.object
            def edited(ob, change):
                bm = bmesh.new(); bm.from_mesh(ob.data); bm.faces.ensure_lookup_table(); change(bm); bm.to_mesh(ob.data); bm.free()
            ball('Sound', 0)
            edited(ball('Holed', 2), lambda bm: bmesh.ops.delete(bm, geom=[bm.faces[0]], context='FACES'))
            edited(ball('Inverted', 4), lambda bm: bmesh.ops.reverse_faces(bm, faces=bm.faces))
            edited(ball('Mixed', 6), lambda bm: bmesh.ops.reverse_faces(bm, faces=[bm.faces[0]]))
            def fold(bm):
                for v in bm.verts:
                    if v.co.z > .2: v.co.z = -.6
            edited(ball('Folded', 8), fold)
            ball('Skin', 10); ball('Cloth', 10.5)
            lamp = bpy.data.objects.new('Key', bpy.data.lights.new('Key', 'AREA')); lamp.hide_viewport = True
            bpy.context.scene.collection.objects.link(lamp)
            bpy.ops.wm.save_as_mainfile(filepath=os.path.abspath('faults.blend'))
            """,
            "modelkit check faults.blend");

        var lines = result.Split('\n');
        faultsOf("Holed").ShouldContain("3 open edges");
        faultsOf("Inverted").ShouldContain("inside out");
        faultsOf("Mixed").ShouldContain("3 edges between faces turned opposite ways");
        faultsOf("Folded").ShouldContain("crosses itself");
        lines.ShouldContain(line => line.StartsWith("Cloth x Skin: ", StringComparison.Ordinal), result);
        faultsOf("Key").ShouldContain("renders but is hidden in the viewport");
        lines.ShouldNotContain(line => line.StartsWith("Sound", StringComparison.Ordinal), result);
        lines.Count(line => line.Contains(" x ", StringComparison.Ordinal)).ShouldBe(1, result);

        string faultsOf(string name) => lines.Where(line => line.StartsWith(name + ":", StringComparison.Ordinal))
            .ShouldHaveSingleItem(result);
    }

    [SkippableFact]
    public async Task ACheckAgainstTheVersionBefore_SaysWhatMovedAndThatTheRestDidNot()
    {
        var result = await RunAsync("""
            import bpy, os
            bpy.ops.wm.read_factory_settings(use_empty=True)
            for x, name in enumerate(('Head', 'Hand', 'Foot')):
                bpy.ops.mesh.primitive_uv_sphere_add(radius=.3, location=(x, 0, 0)); bpy.context.object.name = name
            bpy.ops.wm.save_as_mainfile(filepath=os.path.abspath('v1.blend'))
            max(bpy.data.objects['Hand'].data.vertices, key=lambda v: v.co.x).co.z += .25
            bpy.data.objects.remove(bpy.data.objects['Foot'])
            bpy.ops.mesh.primitive_cube_add(location=(9, 0, 0)); bpy.context.object.name = 'Hat'
            bpy.ops.wm.save_as_mainfile(filepath=os.path.abspath('v2.blend'))
            """,
            """
            modelkit check v2.blend --before v1.blend
            echo --
            modelkit check v2.blend --mirror Head
            modelkit check v2.blend --mirror Hand
            """);

        result.ShouldContain("Hand: moved up to 0.25 since v1.blend");
        result.ShouldContain("Foot: gone since v1.blend");
        result.ShouldContain("Hat: new since v1.blend");
        result.ShouldContain("1 other object is as it was in v1.blend");
        result.ShouldContain("Head: its two sides differ by 0 at most");
        result.ShouldNotContain("Hand: its two sides differ by 0 at most");
    }

    // A limb bent flat by its bone stands again at rest. What the check cannot read it says it did not, or its
    // silence would pass for a clean answer.
    [SkippableFact]
    public async Task AtRest_APosedBodyStandsNeutral_AndWhatTheCheckDoesNotReadIsNamed()
    {
        var result = await RunAsync("""
            import bpy, math, os
            bpy.ops.wm.read_factory_settings(use_empty=True)
            bpy.ops.object.armature_add(); rig = bpy.context.object
            bpy.ops.mesh.primitive_cylinder_add(radius=.1, depth=1, location=(0, 0, .5)); limb = bpy.context.object; limb.name = 'Limb'
            limb.vertex_groups.new(name='Bone').add(range(len(limb.data.vertices)), 1, 'ADD')
            limb.modifiers.new('bend', 'ARMATURE').object = rig
            bone = rig.pose.bones[0]; bone.rotation_mode = 'XYZ'; bone.rotation_euler.x = math.radians(90)
            beads = bpy.data.collections.new('Beads'); beads.objects.link(bpy.data.objects.new('Bead', limb.data))
            copy = bpy.data.objects.new('String', None); copy.instance_type = 'COLLECTION'; copy.instance_collection = beads
            bpy.context.scene.collection.objects.link(copy)
            bpy.ops.wm.save_as_mainfile(filepath=os.path.abspath('limb.blend'))
            """,
            """
            modelkit sheet limb.blend -o posed.png --only Limb --size 160
            modelkit sheet limb.blend -o rest.png --only Limb --size 160 --rest
            modelkit check limb.blend
            """);

        result.ShouldContain("posed.png: 1 object (Limb), 0.2 along X, 1 along Y, 0.2 high");
        result.ShouldContain("rest.png: 1 object (Limb), 0.2 along X, 0.2 along Y, 1 high");
        result.ShouldContain("String: an instance of Beads, not checked");
    }

    // The camera is known, so the fit is held to it: marks projected through it give it back, and a mark put
    // 40 pixels off is the one named. The comparison is then through that camera: with the model where the
    // picture has it the outline lies on the picture's own edge.
    [SkippableFact]
    public async Task AFittedCamera_IsTheOneThePictureWasTakenWith_AndTheOutlineLiesOnThePicture()
    {
        var result = await RunAsync("""
            import bpy, json, math, os
            from bpy_extras.object_utils import world_to_camera_view
            bpy.ops.wm.read_factory_settings(use_empty=True)
            scene = bpy.context.scene
            bpy.ops.mesh.primitive_cube_add(size=1, location=(0, 0, 1)); cube = bpy.context.object; cube.name = 'Box'; cube.scale = (1, .6, 2)
            bpy.context.view_layer.update()
            bpy.ops.wm.save_as_mainfile(filepath=os.path.abspath('box.blend'))
            data = bpy.data.cameras.new('taken'); data.lens = 60
            taken = bpy.data.objects.new('taken', data); scene.collection.objects.link(taken)
            taken.location = (3, -6, 2.4); taken.rotation_euler = (math.radians(79), 0, math.radians(27))
            scene.camera = taken; scene.render.resolution_x, scene.render.resolution_y = 600, 400
            scene.render.engine = 'BLENDER_WORKBENCH'; scene.render.film_transparent = True
            scene.render.filepath = os.path.abspath('photo.png'); bpy.context.view_layer.update()
            bpy.ops.render.render(write_still=True)
            marks = {}
            for i, corner in enumerate(cube.bound_box):
                at = cube.matrix_world @ __import__('mathutils').Vector(corner); seen = world_to_camera_view(scene, taken, at)
                marks[f'corner {i}'] = {'at': list(at), 'px': [seen.x * 600, (1 - seen.y) * 400]}
            json.dump(marks, open('marks.json', 'w'))
            marks['corner 3']['px'][0] += 40
            json.dump(marks, open('wrong.json', 'w'))
            """,
            """
            modelkit fit box.blend marks.json --photo photo.png --camera Front -o fitted.blend
            modelkit fit box.blend wrong.json --photo photo.png --camera Front -o wrong.blend | sed -n 2p
            modelkit compare fitted.blend --photo photo.png --camera Front -o compared.png
            cat > read.py <<'PY'
            import bpy
            at = bpy.data.objects['Front'].matrix_world.translation
            print('CAMERA', [round(v, 2) for v in at], round(bpy.data.objects['Front'].data.lens, 1))
            PY
            blender -b fitted.blend -P read.py 2>&1 | grep -o 'CAMERA.*'
            python3 - <<'PY'
            from PIL import Image
            import numpy as np
            from scipy.ndimage import binary_dilation
            inside = np.asarray(Image.open('photo.png').convert('RGBA'))[..., 3] > 127
            edge = binary_dilation(inside, iterations=3) & ~__import__('scipy.ndimage', fromlist=['x']).binary_erosion(inside, iterations=3)
            sheet = np.asarray(Image.open('compared.png').convert('RGB')).astype(int)
            tile = sheet[-400:, 600:1200]
            line = (tile[..., 0] > 200) & (tile[..., 1] < 90) & (tile[..., 2] < 90)
            print('outline drawn', line.sum() > 500, 'on the edge', round((line & edge).sum() / line.sum(), 2) > .97)
            PY
            """);

        result.ShouldContain("CAMERA [3.0, -6.0, 2.4] 60.0");
        result.ShouldContain("corner 3");
        result.ShouldContain("outline drawn True on the edge True");
    }

    // A box the camera sees at 60 pixels a unit, 120 by 240 of them, is the picture. One side pulled out half
    // a unit is 30 pixels too far, a fifth of what is then drawn, and takes with it the marks that name
    // something on that side: a vertex group, a bone, an object. One given as a place cannot follow the model.
    [SkippableFact]
    public async Task AComparisonWithTheVersionBefore_SaysWhichIsNearerThePicture_AndByHowMuch()
    {
        var result = await RunAsync(BoxAndItsPicture, """
            modelkit compare wide.blend --photo cut.png --camera Front --marks marks.json --before right.blend -o worse.png
            echo --
            modelkit compare right.blend --photo cut.png --camera Front --marks marks.json --before wide.blend -o better.png | grep -E '^(outline|marks|side):'
            echo --
            modelkit compare right.blend --photo cut.png --camera Front --marks marks.json --before right.blend -o same.png | grep -E '^(outline|marks|side):'
            echo --
            modelkit compare wide.blend --photo cut.png --camera Front -o alone.png
            echo '{"side": {"at": "Box/nowhere", "px": [1, 2]}}' > unknown.json
            modelkit compare wide.blend --photo cut.png --camera Front --marks unknown.json -o unknown.png
            blender -b right.blend --python-expr "import bpy, os; bpy.data.objects['Box'].name = 'Crate'; bpy.ops.wm.save_as_mainfile(filepath=os.path.abspath('crate.blend'))" > crate.log 2>&1
            modelkit compare wide.blend --only Box --photo cut.png --camera Front --before crate.blend -o crate.png 2>&1; echo "ended $?"
            """);

        var runs = result.Split("--\n");
        runs[0].ShouldContain("outline: 80.0% shared with the picture's, 100.0% in right.blend: worse; 30 px outside it near (389, ");
        runs[0].ShouldContain("marks: 26.0 px off (root mean square of 4), 0.0 in right.blend: worse");
        runs[0].ShouldContain("side: 30.0 px off, 0.0 in right.blend: worse");
        runs[0].ShouldContain("hand: 30.0 px off, 0.0 in right.blend: worse");
        runs[0].ShouldContain("lamp: 30.0 px off, 0.0 in right.blend: worse");
        runs[0].ShouldContain("other side: 0.0 px off, 0.0 in right.blend: the same");
        runs[0].ShouldContain("a place: given as coordinates, which do not move with the model");
        runs[1].ShouldContain("outline: 100.0% shared with the picture's, 80.0% in wide.blend: better");
        runs[1].ShouldContain("marks: 0.0 px off (root mean square of 4), 26.0 in wide.blend: better");
        runs[2].ShouldContain("outline: 100.0% shared with the picture's, 100.0% in right.blend: the same");
        runs[2].ShouldContain("side: 0.0 px off, 0.0 in right.blend: the same");
        runs[3].ShouldContain("outline: 80.0% shared with the picture's; 30 px outside it near (389, ");
        runs[3].ShouldContain("side: Box has no vertex group or bone called nowhere");
        runs[3].ShouldContain("modelkit: in crate.blend, no object or collection that renders is called Box. There are: Crate\nended 1");
    }

    // The subject is found by the picture's own transparency (above), by a plain background, whose enclosed
    // parts count as the subject on both sides, or by a mask. Over a busy one nothing is made up.
    [SkippableFact]
    public async Task TheSubjectOfAPicture_IsFoundOnAPlainBackgroundOrInAMask_AndOtherwiseNotScored()
    {
        var result = await RunAsync(BoxAndItsPicture, """
            python3 - <<'PY'
            from PIL import Image
            import numpy as np
            cut = Image.open('cut.png').convert('RGBA')
            plain = Image.new('RGBA', cut.size, (225, 228, 230, 255)); plain.alpha_composite(cut)
            plain = np.asarray(plain.convert('RGB')).copy(); plain[180:220, 280:320] = (225, 228, 230)
            Image.fromarray(plain).save('plain.jpg', quality=88)
            noise = np.random.default_rng(1).integers(0, 255, (400, 600, 3), np.uint8)
            Image.composite(cut.convert('RGB'), Image.fromarray(noise), cut.getchannel('A')).save('busy.png')
            cut.getchannel('A').save('mask.png'); cut.getchannel('A').resize((300, 300)).save('square.png')
            PY
            modelkit compare wide.blend --photo plain.jpg --camera Front -o a.png | grep ^outline
            modelkit compare wide.blend --photo busy.png --camera Front -o b.png | grep ^outline
            modelkit compare wide.blend --photo busy.png --camera Front --mask mask.png -o c.png | grep ^outline
            modelkit compare wide.blend --photo busy.png --camera Front --mask square.png -o d.png 2>&1; echo "ended $?"
            """);

        var said = result.Split('\n');
        said[0].ShouldMatch("^outline: (79|80)[.][0-9]% shared with the picture's; (29|30|31) px outside it near");
        said[1].ShouldStartWith("outline: not scored, the picture's background is not plain");
        said[2].ShouldStartWith("outline: 80.0% shared with the picture's; 30 px outside it near");
        said[3].ShouldContain("square.png is 300 x 300 and the picture 600 x 400");
        said[4].ShouldBe("ended 1");
    }

    // A fit takes the same names, where the model already has the points.
    [SkippableFact]
    public async Task AFit_TakesAPointOfTheModelByName()
    {
        var result = await RunAsync(BoxAndItsPicture, """
            python3 - <<'PY'
            import json
            at = {f'{x}{y}{z}': [x, y - .5 if y else -.5, z] for x in (-1, 1) for y in (0, 1) for z in (-2, 2)}
            marks = {name: {'at': p, 'px': [300 + 600 * p[0] / (p[1] + 10.5), 200 - 600 * p[2] / (p[1] + 10.5)]} for name, p in at.items()}
            marks['side'] = {'at': 'Box/side', 'px': [360, 200]}
            json.dump(marks, open('named.json', 'w'))
            PY
            modelkit fit right.blend named.json --photo cut.png --camera Again -o again.blend
            blender -b again.blend --python-expr "import bpy; print('SCENES', len(bpy.data.scenes))" 2>&1 | grep -o 'SCENES.*'
            """);

        result.ShouldContain("side: 0.0 px off");
        result.ShouldContain("SCENES 1");
    }

    [SkippableFact]
    public async Task APackedFile_IsSmallerThanBlendersOwnCompression_AndOpensTheSame()
    {
        var result = await RunAsync("""
            import bpy, os
            bpy.ops.wm.read_factory_settings()
            bpy.ops.mesh.primitive_ico_sphere_add(subdivisions=7)
            for v in bpy.context.object.data.vertices: v.co *= 1 + .01 * ((v.index * 7919) % 97) / 97
            bpy.ops.wm.save_as_mainfile(filepath=os.path.abspath('big.blend'), compress=True)
            """,
            """
            modelkit pack big.blend -o small.blend
            python3 -c "import os; print('smaller', os.path.getsize('small.blend') < os.path.getsize('big.blend'))"
            for f in big small; do blender -b $f.blend --python-expr "import bpy; print('HAS', len(bpy.context.object.data.vertices), len(bpy.data.workspaces))" 2>&1 | grep -o 'HAS.*'; done | uniq | wc -l
            """);

        result.ShouldEndWith("smaller True\n1\n");
    }

    // A script of the agent's own uses the same functions, in the Python Blender runs it with.
    [SkippableFact]
    public async Task AScriptInsideBlender_ImportsTheKit()
    {
        var result = await RunAsync("import modelkit; open('imported', 'w').write(str(callable(modelkit.sheet)))",
            "cat imported");

        result.ShouldBe("True");
    }

    // right.blend is what cut.png was taken of, through the camera both files hold; in wide.blend one side of
    // the box is half a unit out, with the bone and the lamp that are on it.
    private const string BoxAndItsPicture = """
        import bpy, json, math, os
        bpy.ops.wm.read_factory_settings(use_empty=True)
        scene = bpy.context.scene
        bpy.ops.mesh.primitive_cube_add(size=1); box = bpy.context.object; box.name = 'Box'
        for v in box.data.vertices: v.co = (v.co.x * 2, v.co.y, v.co.z * 4)
        front = [v.index for v in box.data.vertices if v.co.y < 0]
        box.vertex_groups.new(name='side').add([i for i in front if box.data.vertices[i].co.x > 0], 1, 'ADD')
        box.vertex_groups.new(name='other').add([i for i in front if box.data.vertices[i].co.x < 0], 1, 'ADD')
        bpy.ops.object.armature_add(location=(1, -.5, 1)); rig = bpy.context.object; rig.name = 'Rig'; rig.data.bones[0].name = 'hand'
        lamp = bpy.data.objects.new('Lamp', None); lamp.location = (1, -.5, -1); lamp.hide_viewport = True
        scene.collection.objects.link(lamp)
        eye = bpy.data.objects.new('Front', bpy.data.cameras.new('Front')); scene.collection.objects.link(eye)
        eye.data.lens = 36; eye.data.sensor_width = 36
        eye.location = (0, -10.5, 0); eye.rotation_euler = (math.radians(90), 0, 0)
        scene.camera = eye; scene.render.resolution_x, scene.render.resolution_y = 600, 400
        scene.render.engine = 'BLENDER_WORKBENCH'; scene.render.film_transparent = True
        scene.render.filepath = os.path.abspath('cut.png')
        bpy.ops.render.render(write_still=True)
        bpy.ops.wm.save_as_mainfile(filepath=os.path.abspath('right.blend'))
        for v in box.data.vertices: v.co.x += .5 * (v.co.x > 0)
        rig.location.x += .5; lamp.location.x += .5
        bpy.ops.wm.save_as_mainfile(filepath=os.path.abspath('wide.blend'))
        json.dump({'side': {'at': 'Box/side', 'px': [360, 200]}, 'other side': {'at': 'Box/other', 'px': [240, 200]},
                   'hand': {'at': 'Rig/hand', 'px': [360, 140]}, 'lamp': {'at': 'Lamp', 'px': [360, 260]},
                   'a place': {'at': [1, -.5, 2], 'px': [360, 80]}}, open('marks.json', 'w'))
        """;

    // Makes the .blend, then runs the commands over it, and answers what they printed.
    // The software driver that draws here is told to compile its shaders quickly, not well (SandboxToolingE2ETests).
    private async Task<string> RunAsync(string blenderScript, string commands)
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var answer = await client.CallToolAsync("fs_exec", new Dictionary<string, object?>
        {
            ["path"] = "",
            ["command"] = $"""
                mkdir -p {InTheContainer} && cd {InTheContainer} || exit 9
                export GALLIVM_PERF=nopt LP_NUM_THREADS=2
                cat > make.py <<'MAKE'
                {blenderScript}
                MAKE
                blender -b --factory-startup --python-exit-code 1 --python make.py > make.log 2>&1 || cat make.log
                {commands}
                """,
            ["timeoutSeconds"] = 150
        }, cancellationToken: cts.Token);

        var result = JsonDocument.Parse(string.Join("\n", answer.Content.OfType<TextContentBlock>().Select(c => c.Text)))
            .RootElement;
        result.GetProperty("exitCode").GetInt32().ShouldBe(0, result.ToString());
        return result.GetProperty("stdout").GetString()!;
    }
}