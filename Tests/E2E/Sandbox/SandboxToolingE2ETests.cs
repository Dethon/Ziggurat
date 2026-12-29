using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.Sandbox;

// What the image ships so a command does not install it: left to themselves agents pip-install a PDF
// reader, an OCR engine and a speech model into a venv per task, and what only apt can install they
// cannot have at all — a command is unprivileged. Held as the command's user sees it, under the minimal PATH a command gets,
// because a tool installed where only root's PATH finds it is a tool the agent installs again.
[Trait("Category", "E2E")]
[Collection(SandboxE2EToolsCollection.Name)]
public partial class SandboxToolingE2ETests(SandboxE2EFixture fixture) : IAsyncLifetime
{
    private readonly string _work = $"tooling-{Guid.NewGuid():N}";

    private string InTheContainer => $"{SandboxE2EFixture.ContainerWorkspace}/{_work}";

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        if (!fixture.Available)
        {
            return Task.CompletedTask;
        }

        var work = Path.Combine(fixture.WorkspaceOnHost, _work);
        if (Directory.Exists(work))
        {
            Directory.Delete(work, recursive: true);
        }

        return Task.CompletedTask;
    }

    // One document through every tool that would touch it: an Office conversion writes the PDF, poppler
    // reads its text and renders its page, and the OCR reads the rendering back — in Spanish, which is
    // a language pack the image has to carry. Each step's output is the next one's input, so a tool
    // that is present but broken under the command's user reddens here too.
    [SkippableFact]
    public async Task ADocument_IsConvertedReadRenderedAndRecognised_WithNothingInstalled()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var result = await ExecAsync(client,
            $"mkdir -p {InTheContainer} && cd {InTheContainer} && printf 'Glucosa de hoy\\n' > note.txt "
            + "&& soffice --headless --convert-to pdf note.txt >/dev/null 2>&1 "
            + "&& pdftotext note.pdf - | head -1 "
            + "&& qpdf --show-npages note.pdf "
            + "&& pdftoppm -r 200 -png -singlefile note.pdf page "
            + "&& tesseract page.png - -l spa 2>/dev/null | head -1 "
            + "&& identify -format '%m\\n' page.png "
            + "&& exiftool -s3 -MIMEType note.pdf "
            + "&& gs -q -dNOPAUSE -dBATCH -sDEVICE=bbox note.pdf 2>&1 | grep -c '^%%BoundingBox'",
            cts.Token);

        Stdout(result).ShouldBe("Glucosa de hoy\n1\nGlucosa de hoy\nPNG\napplication/pdf\n1\n", result.ToString());
    }

    // The command-line tools a script reaches for, each doing a little of its work rather than naming
    // its version: a compiler that links, a search that finds, an archive that comes back whole.
    [SkippableFact]
    public async Task TheCommandLineTools_Work_WithNothingInstalled()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var result = await ExecAsync(client,
            $"mkdir -p {InTheContainer} && cd {InTheContainer} "
            + "&& printf '# Hoy\\n' | pandoc -f markdown -t html "
            + "&& sqlite3 :memory: 'select 6*7' "
            + "&& printf 'uno\\ndos\\n' > words.txt && rg -c dos words.txt "
            + "&& zip -q words.zip words.txt && 7z a -bso0 -bsp0 words.7z words.txt && 7z l -ba words.7z | wc -l "
            + "&& unzip -p words.zip words.txt | wc -l "
            + "&& printf '#include <stdio.h>\\nint main(void){puts(\"built\");return 0;}\\n' > hello.c && gcc -o hello hello.c && ./hello "
            + "&& ffmpeg -v error -f lavfi -i sine=frequency=440:duration=1 -ac 1 -ar 16000 tone.wav "
            + "&& ffprobe -v error -show_entries stream=sample_rate -of csv=p=0 tone.wav "
            + "&& uv --version | cut -d' ' -f1",
            cts.Token);

        Stdout(result).ShouldBe("<h1 id=\"hoy\">Hoy</h1>\n42\n1\n1\n2\nbuilt\n16000\nuv\n", result.ToString());
    }

    // The Python packages the image pins (McpServerSandbox/python-requirements.txt), in the system's
    // own Python as the command's user imports them: every line of that file is installed at that
    // version, so the file is the whole truth about what a command finds. The imports beside it are the
    // ones whose native half is what breaks — a wheel that installs and cannot load.
    [SkippableFact]
    public async Task ThePinnedPythonPackages_AreInstalledAtTheirPins_AndImport()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var pins = Pin().Matches(File.ReadAllText(
                Path.Combine(TestHelpers.FindSolutionRoot(), "McpServerSandbox", "python-requirements.txt")))
            .Select(m => (Name: m.Groups["name"].Value, Version: m.Groups["version"].Value)).ToList();
        pins.Count.ShouldBeGreaterThan(20);

        var result = await ExecAsync(client,
            $"mkdir -p {InTheContainer} && cd {InTheContainer} "
            + "&& ffmpeg -v error -f lavfi -i sine=frequency=440:duration=1 -ac 1 -ar 16000 tone.wav "
            + "&& python3 -c \"import importlib.metadata as m, sys\n"
            + "for name in sys.argv[1:]: print(name + '==' + m.version(name))\n"
            + "import numpy, scipy, pandas, matplotlib, PIL, cv2, fitz, pdfplumber, pypdf, pytesseract, lxml, bs4\n"
            + "import openpyxl, docx, pptx, yaml, requests, yt_dlp\n"
            + "import skimage, pillow_heif, trimesh, pygltflib, fast_simplification, manifold3d, shapely, mapbox_earcut, rtree\n"
            + "print('imported')\n"
            + "from faster_whisper.audio import decode_audio\n"
            + "print(len(decode_audio('tone.wav')))\" " + string.Join(' ', pins.Select(p => p.Name)),
            cts.Token);

        // The recording decoded is as far as speech goes with no model, which is fetched from the
        // network on first use: faster-whisper asks only for `av>=11` and the newest av it resolved
        // to (19) imported and then refused every file, so the decode is run, not the import.
        Stdout(result).ShouldBe(string.Concat(pins.Select(p => $"{p.Name}=={p.Version}\n")) + "imported\n16000\n",
            result.ToString());
    }

    // One picture through every tool that would touch it: a vector drawn to pixels by librsvg and by
    // ImageMagick (whose SVG reading is librsvg's command, so without it `convert` writes nothing),
    // re-encoded for the web, shrunk three ways, thumbnailed, traced back to a vector, and written and
    // read as a phone's photo — HEIC and AVIF, which ImageMagick lists and cannot decode without
    // libheif's plugins. Each step's output is a later one's input.
    [SkippableFact]
    public async Task AnImage_IsDrawnReencodedShrunkAndTraced_WithNothingInstalled()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var result = await ExecAsync(client, $$"""
            set -e
            mkdir -p {{InTheContainer}} && cd {{InTheContainer}}
            printf '%s' '<svg xmlns="http://www.w3.org/2000/svg" width="64" height="48"><defs><linearGradient id="g"><stop offset="0" stop-color="red"/><stop offset="1" stop-color="blue"/></linearGradient></defs><rect width="64" height="48" fill="white"/><circle cx="32" cy="24" r="20" fill="url(#g)"/></svg>' > logo.svg
            rsvg-convert -w 128 logo.svg -o logo.png
            convert logo.svg magick.png
            cwebp -quiet logo.png -o logo.webp && dwebp -quiet logo.webp -o unwebp.png
            pngquant --force --output quant.png 16 logo.png
            optipng -quiet -out opti.png logo.png
            convert logo.png logo.gif && gifsicle --colors 8 logo.gif -o small.gif 2>/dev/null
            convert logo.png logo.jpg && jpegoptim -q -m60 logo.jpg
            vips thumbnail logo.png thumb.png 32
            convert logo.png -threshold 50% logo.pbm && potrace -s logo.pbm -o traced.svg
            python3 -c "
            from PIL import Image
            import pillow_heif
            pillow_heif.register_heif_opener()
            Image.open('logo.png').save('logo.heic')
            Image.open('logo.png').save('logo.avif')"
            convert logo.heic unheic.png && convert logo.avif unavif.png
            printf 'digraph{a->b}' | dot -Tpng -o graph.png
            identify -format '%f %m %wx%h\n' logo.png magick.png logo.webp unwebp.png opti.png small.gif logo.jpg thumb.png unheic.png unavif.png
            identify -format '%f %m\n' graph.png
            python3 -c "
            from PIL import Image
            from skimage import io, measure
            print(Image.open('quant.png').mode, len(measure.find_contours(io.imread('logo.png', as_gray=True), 0.5)))"
            grep -c '<path' traced.svg
            """, cts.Token);

        Stdout(result).ShouldBe(
            "logo.png PNG 128x96\nmagick.png PNG 64x48\nlogo.webp WEBP 128x96\nunwebp.png PNG 128x96\n"
            + "opti.png PNG 128x96\nsmall.gif GIF 128x96\nlogo.jpg JPEG 128x96\nthumb.png PNG 32x24\n"
            + "unheic.png PNG 128x96\nunavif.png PNG 128x96\ngraph.png PNG\nP 1\n1\n",
            result.ToString());
    }

    // One model through every tool that would touch it: built, cut by another (manifold3d is the
    // engine behind trimesh's booleans), simplified, extruded from an outline, queried, written as glTF
    // and read back, converted and packed on the command line, then imported, rendered and exported by
    // Blender with no display. The render is Cycles on the CPU, the one engine that needs no graphics
    // device; a pixel on the model is opaque and a corner is not.
    [SkippableFact]
    public async Task AModel_IsBuiltCutSimplifiedConvertedAndRendered_WithNothingInstalled()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var result = await ExecAsync(client, $$"""
            set -e
            mkdir -p {{InTheContainer}} && cd {{InTheContainer}}
            python3 -c "
            import trimesh, pygltflib, fast_simplification, shapely.geometry as g
            ball = trimesh.creation.icosphere(subdivisions=3)
            cut = ball.difference(trimesh.creation.box(extents=(1, 1, 1)).apply_translation((1, 0, 0)))
            print(len(ball.faces), cut.is_watertight, cut.volume < ball.volume)
            print(len(fast_simplification.simplify(ball.vertices, ball.faces, target_count=320)[1]))
            print(trimesh.creation.extrude_polygon(g.box(0, 0, 2, 1), height=3).volume)
            print(ball.nearest.on_surface([[2, 0, 0]])[1].round(3)[0])
            ball.export('ball.glb')
            print(len(pygltflib.GLTF2().load('ball.glb').meshes))"
            assimp export ball.glb ball.obj >/dev/null && grep -c '^f ' ball.obj
            gltfpack -i ball.glb -o packed.glb -si 0.25 >/dev/null && assimp info packed.glb | awk '/^Faces:/ { print ($2 < 1280) }'
            cat > render.py <<'PY'
            import bpy, os
            bpy.ops.wm.read_factory_settings(use_empty=True)
            bpy.ops.import_scene.gltf(filepath=os.path.abspath('ball.glb'))
            ball = next(o for o in bpy.data.objects if o.type == 'MESH')
            print('faces', len(ball.data.polygons))
            bpy.ops.object.light_add(type='SUN', location=(4, -4, 6))
            bpy.ops.object.camera_add(location=(0, -4, 0), rotation=(1.5708, 0, 0))
            scene = bpy.context.scene
            scene.camera = bpy.context.object
            scene.render.engine = 'CYCLES'
            scene.cycles.device = 'CPU'
            scene.cycles.samples = 4
            scene.render.resolution_x, scene.render.resolution_y = 64, 48
            scene.render.film_transparent = True
            scene.render.filepath = os.path.abspath('shot.png')
            bpy.ops.render.render(write_still=True)
            bpy.ops.wm.stl_export(filepath=os.path.abspath('ball.stl'))
            PY
            blender -b --factory-startup --python-exit-code 1 --python render.py 2>&1 | grep '^faces'
            identify -format '%m %wx%h\n' shot.png
            python3 -c "
            import trimesh
            from PIL import Image
            shot = Image.open('shot.png').convert('RGBA')
            print(shot.getpixel((32, 24))[3], shot.getpixel((1, 1))[3], len(trimesh.load('ball.stl').faces))"
            """, cts.Token);

        Stdout(result).ShouldBe("1280 True True\n320\n6.0\n1.0\n1\n1280\n1\nfaces 1280\nPNG 64x48\n255 0 1280\n",
            result.ToString());
    }

    // Cycles on whatever AMD GPU the sandbox's host has, with nothing to set up: this Blender is built
    // with HIP RT and uses it unasked, AMD's libraries load under the names it looks for them by, and
    // both kinds of kernel are there, one card of each generation named, because the kit runs on any
    // machine. No suite's machine need have such a card, so the render itself is not here: this holds
    // what the image carries, without which a host that has one renders on its CPU.
    [SkippableFact]
    public async Task CyclesOnAnAmdGpu_HasHardwareRayTracingOnAndItsKernels()
    {
        Skip.If(RuntimeInformation.OSArchitecture == Architecture.Arm64, "blender.org has no build for arm64 Linux");
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var result = await ExecAsync(client, $$"""
            set -e
            mkdir -p {{InTheContainer}} && cd {{InTheContainer}}
            cat > amd.py <<'PY'
            import _cycles, bpy, ctypes, cycles, os
            print('built with HIP RT', _cycles.get_device_types()[5])
            print('used unasked', bpy.context.preferences.addons['cycles'].preferences.use_hiprt)
            blender = os.path.dirname(os.path.realpath(bpy.app.binary_path))
            for library in ('libamdhip64.so', 'libhiprtc.so', os.path.join(blender, 'lib', 'libhiprt64.so')):
                ctypes.CDLL(library)
            print('libraries load')
            for card in ('gfx1010', 'gfx1030', 'gfx1100', 'gfx1150', 'gfx1200'):
                sizes = [os.path.getsize(os.path.join(os.path.dirname(cycles.__file__), 'lib', kernel))
                         for kernel in (f'kernel_{card}.fatbin.zst', f'kernel_rt_{card}.hipfb.zst')]
                print('kernels', card, min(sizes) > 100_000)
            PY
            blender -b --factory-startup --python-exit-code 1 --python amd.py 2>&1 | grep -E '^(built|used|libraries|kernels|[A-Za-z]+Error)'
            """, cts.Token);

        Stdout(result).ShouldBe(
            "built with HIP RT True\nused unasked True\nlibraries load\n"
            + "kernels gfx1010 True\nkernels gfx1030 True\nkernels gfx1100 True\nkernels gfx1150 True\nkernels gfx1200 True\n",
            result.ToString());
    }

    // Blender brings a Python of its own, which sees none of the packages above: what a script inside
    // it works a mesh or a picture with is installed there too. The render is EEVEE's, which wants a
    // graphics driver and no display; with no GPU here that driver is Mesa's software one, which compiles
    // EEVEE's shaders for the processor: left unoptimised, on two threads and with no shadows to compile for,
    // that is most of the time this took.
    [SkippableFact]
    public async Task AScriptInsideBlender_HasItsPackagesAndRendersWithEevee()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var result = await ExecAsync(client, $$"""
            set -e
            mkdir -p {{InTheContainer}} && cd {{InTheContainer}}
            cat > eevee.py <<'PY'
            import bpy, os, scipy.spatial, trimesh
            from PIL import Image
            ball = trimesh.creation.icosphere(subdivisions=2)
            print('hull', len(scipy.spatial.ConvexHull(ball.vertices).simplices))
            print('cut', ball.difference(trimesh.creation.box(extents=(1, 1, 1))).is_watertight)
            scene = bpy.context.scene
            scene.render.engine = 'BLENDER_EEVEE'
            scene.eevee.taa_render_samples = 1
            scene.eevee.use_shadows = False
            scene.render.resolution_x, scene.render.resolution_y = 64, 48
            scene.render.film_transparent = True
            scene.render.image_settings.color_mode = 'RGBA'
            scene.render.filepath = os.path.abspath('eevee.png')
            bpy.ops.render.render(write_still=True)
            shot = Image.open('eevee.png')
            print('shot', shot.size, shot.getpixel((32, 24))[3], shot.getpixel((1, 1))[3])
            PY
            GALLIVM_PERF=nopt LP_NUM_THREADS=2 blender -b --factory-startup --python-exit-code 1 --python eevee.py 2>&1 | grep -E '^(hull|cut|shot|[A-Za-z]+Error)'
            """, cts.Token);

        Stdout(result).ShouldBe("hull 320\ncut True\nshot (64, 48) 255 0\n", result.ToString());
    }

    // What a program a command downloads loads at run time and no command can install: the shared
    // libraries a headless Chromium (Playwright's, the full build and the headless shell) names as
    // needed, and EGL, which EEVEE opens. Loaded rather than listed, so one whose own
    // dependency is missing counts as missing. The browser itself stays a download — fetching one here
    // would make the suite wait on the network — and it draws emoji with the font named last.
    [SkippableFact]
    public async Task TheLibrariesADownloadedBrowserLoads_AreAllThere()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var client = await fixture.ConnectAsync(cts.Token);
        string[] libraries =
        [
            "libglib-2.0.so.0", "libgobject-2.0.so.0", "libgio-2.0.so.0", "libnspr4.so", "libnss3.so",
            "libnssutil3.so", "libsmime3.so", "libatk-1.0.so.0", "libatk-bridge-2.0.so.0", "libatspi.so.0",
            "libdbus-1.so.3", "libcups.so.2", "libexpat.so.1", "libxcb.so.1", "libxkbcommon.so.0",
            "libasound.so.2", "libgbm.so.1", "libX11.so.6", "libXext.so.6", "libXcomposite.so.1",
            "libXdamage.so.1", "libXfixes.so.3", "libXrandr.so.2", "libcairo.so.2", "libpango-1.0.so.0",
            "libudev.so.1", "libEGL.so.1"
        ];

        var result = await ExecAsync(client, $$"""
            python3 -c "
            import ctypes, sys
            def missing(name):
                try: ctypes.CDLL(name)
                except OSError: return True
            print(' '.join(filter(missing, sys.argv[1:])) or 'all there')" {{string.Join(' ', libraries)}}
            fc-list 'Noto Color Emoji' family | sort -u
            """, cts.Token);

        Stdout(result).ShouldBe("all there\nNoto Color Emoji\n", result.ToString());
    }

    // The home is every conversation's, and LibreOffice locks the profile it keeps there: of three
    // conversions started together two ended 1 having written nothing. Each run gets a profile of
    // its own (the image's soffice), so two conversations converting at once both get their file.
    [SkippableFact]
    public async Task OfficeConversionsStartedTogether_EachWriteTheirFile()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var result = await ExecAsync(client,
            $"mkdir -p {InTheContainer} && cd {InTheContainer} "
            + "&& for i in 1 2 3; do printf 'doc\\n' > d$i.txt; done "
            + "&& for i in 1 2 3; do (soffice --headless --convert-to pdf d$i.txt >/dev/null 2>&1; echo \"$i ended $?\") & done; wait; "
            + "ls d*.pdf; ls -d ~/.config/libreoffice /tmp/soffice.* 2>/dev/null | wc -l",
            cts.Token);

        Stdout(result).Split('\n', StringSplitOptions.RemoveEmptyEntries).Order().ToList()
            .ShouldBe(["0", "1 ended 0", "2 ended 0", "3 ended 0", "d1.pdf", "d2.pdf", "d3.pdf"], result.ToString());
    }

    [GeneratedRegex(@"(?m)^(?<name>[A-Za-z0-9._-]+)==(?<version>\S+)$")]
    private static partial Regex Pin();

    private static string Stdout(JsonElement result)
    {
        result.GetProperty("exitCode").GetInt32().ShouldBe(0, result.ToString());
        return result.GetProperty("stdout").GetString()!;
    }

    private static async Task<JsonElement> ExecAsync(McpClient client, string command, CancellationToken ct)
    {
        var result = await client.CallToolAsync("fs_exec", new Dictionary<string, object?>
        {
            ["path"] = "",
            ["command"] = command,
            ["timeoutSeconds"] = 150
        }, cancellationToken: ct);

        return JsonDocument.Parse(string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text)))
            .RootElement.Clone();
    }
}