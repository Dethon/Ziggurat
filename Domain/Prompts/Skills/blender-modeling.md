---
name: blender-modeling
description: Making or reworking a 3D model with Blender in the sandbox — a figure, a character, a prop, a machine, a whole scene — from pictures of it or from words, and every later correction of one ("make a model in blender that looks like these photos", "the hands look wrong", "the back should be flatter"). Not for converting, measuring or only rendering a model somebody already made. The order of work, bodies built bare and neutral first, the clay turnaround, the checks, handing over the .blend.
description-budget: 125
# What one figure delivered 26 times taught (2026-12-23 to 28, 8,194 calls, 48 corrections by the person;
# the counts are approximate and overlap): 11 of the corrections were of a side, a back or a 45° view that
# had not been shown or judged, 7 of a body wrong under its clothes or its pose, 6 of a proportion. No
# geometry check looks for any of them. So the body teaches the order that finds those before the person
# does, and only the facts about Blender that cost a delivery or hours; how to write bpy it leaves out.
# Read once by a conversation that models (measured 1,716 on 2026-12-28).
body-budget: 1750
served-by: mcp-sandbox
claims:
# The trigger claim: a request of this kind loads the skill.
- blender-modeling.loads-for-a-model: A request to make or rework a 3D model loads the blender-modeling skill before anything is built.
- blender-modeling.looked-at-before-it-is-shown: A model is rendered and the picture read before its file is shown to the person.
- blender-modeling.bare-neutral-body-first: A figure's body is built bare, whole and in a neutral pose, and approved from all sides, before it is posed and dressed.
- blender-modeling.opens-as-it-renders: The delivered file shows in the viewport the lights and objects its render shows.
---

The person will open the file, orbit it, hide the clothes and the scenery, and pose it. Build it and look at it the way they will. The `sandbox` skill has how commands run and what is installed; load it too.

### The order of work

Each stage is fitted to the one before it, so a mistake left in an early stage is paid for again in every later one. A stage is done when its turnaround (below) shows nothing you would correct.

1. **Read the references.** Enlarge every region of every picture. In `notes.md`, list the parts and, for each, the pictures that show it, what it touches, what passes in front of it and behind, and what no picture shows and you will infer. Left and right are the subject's own. Measure proportions off the pictures as ratios (heads of height, foot to head, upper arm to forearm, ribcage to waist, a finger's width to its length) and hold them to real anatomy wherever the style does not depart from it on purpose.
2. **Fit a camera to each picture.** Solve its angles, distance and scale (`scipy.optimize.least_squares`) from landmarks on rigid parts at different depths. One shape has to satisfy every camera at once: a camera moved until a part lines up hides that the part is wrong.
3. **Block out everything**, secondary figures and base included, at one rough level, and settle sizes and positions there. Then detail the parts, the worst first.
4. **Bodies: bare, then posed, then dressed.**
   - Build the whole body bare and neutral, arms down: joint centres and bone lengths first, left equal to right, then ribcage and pelvis, then muscle and soft tissue, as one continuous mesh from the neck to the fingertips and toes. Do the same for a body that clothes or scenery will cover, because what covers it takes its shape.
   - Pose it by turning joints within a human range, bone lengths and trunk unchanged. A hand that falls short is an angle, a collarbone or a proportion to correct, never a longer arm or a chest moved out of its way.
   - Then fit clothes, straps and hair over the posed surface.
   - A head is a skull with sockets: the eyes sit inside, behind lids with thickness, and the mouth is a cavity. A stylised face still has a profile.
5. **Machines, props and wreckage.** Every piece is attached to something. Damage is in the material: a sheet with thickness that bends, splits through and peels, not a whole beam with spikes added.
6. **Materials and lights last.** All of one skin has one material and the same lights: a part with its own material or its own light links comes out another colour.

### Shaping a surface

- Organic forms are rings of quads lofted along the bones under a Subdivision modifier. Keep the vertex order between passes, so what was fitted to the surface can follow it. Primitives fused by a voxel remesh are for the blockout.
- Reshape a form over its whole extent and fade out well past the fault. A patch the size of the fault leaves a ridge or a groove at its edge.
- Where the amount is a matter of taste (rounder, narrower, less prominent), render three amounts from one camera and choose. "Tone it down" is part of the way back.

### The turnaround

One sheet of the part **alone**, everything else hidden, in matt clay: eight directions around it, one from above, one from below, and one lit from the side at a low angle, which shows ridges that front light hides. For a body, first neutral and bare, then posed, then dressed. `BLENDER_WORKBENCH` renders a view in under a second with no GPU (`scene.display.shading`: `light = 'STUDIO'`, `color_type = 'SINGLE'`, `show_cavity = True`, `show_specular_highlight = False`). Its light hardly shows a shallow ridge: the low side view is EEVEE's, with one sun about 10° off the surface.

Read the sheet and write down every fault before you correct one. Look hardest where forms meet: neck, shoulder and armpit, hip and thigh, the back of the knee, wrist, heel, the corners of the mouth. The angles of the references are the ones you have already fitted; the faults people find are at the sides and the back. Judge shape in clay, because a highlight changes how wide a part looks.

Compare with the reference, and with the version before, from the same camera, side by side.

### Checks by number

On the evaluated meshes of the saved file: open edges, a mesh that crosses itself, parts that pass through each other (`BVHTree.overlap`) outside the contacts you list as meant, loose pieces, left against right on the neutral body, feet on the ground, and that nothing outside the request moved (hash the vertices before and after). These find breakage. Only the turnaround says that a shoulder looks human.

### Handing over

- Show the clay turnaround of the blockout and of the neutral body as soon as each exists: a correction there costs minutes.
- Reopen the saved file as the person will. Every light and object the render uses is on in the viewport too (`hide_viewport` and `hide_get()` against `hide_render`, in every scene and view layer), or Rendered view is black where F12 is not. Leave a named camera and a collection for each part.
- For the size limit of a shown file, save with `compress=False` and repack it with `python3`: `compression.zstd.compress(data, level=19)`. Blender opens the result as it is, well under what `compress=True` writes.
- With the .blend, show one sheet: reference, before, after. Say what you inferred and which parts are still rough. It is finished when every part on the list has been compared.

### A correction from the person

It names what they see, not the cause. A chest that looks stretched can be arms that are too long, over a ribcage that is too narrow. Go back to the earliest stage that is wrong and rebuild from there; a second correction of the same place means the stage under it is wrong. Look for the same fault on the other side and in the parts like it, and leave the rest as it was. One that arrives while you work joins the pass you are in.

### Working files

- One `kit.py` holds what every pass needs (load, isolate a part, turnaround, comparison, checks), and each part has one script. Keep using them: only the .blend carries a version number, and one the person has been shown is never overwritten. After the first delivery the saved .blend is the source, opened and changed.
- `notes.md` also holds units, axes, cameras, bone lengths, what the person decided and the next step, so a turn cut off or a conversation compacted goes on from it.
- Clay for shape, EEVEE for materials, Cycles for the final pictures. Run one Blender at a time: a full scene can take all the memory the sandbox has, and the run ends with exit 137, so hide what a close-up does not show.
- An armature with plain weights is enough to pose. Corrective shapes and pose libraries are for a figure the person asked to move, once the body is approved: every later change to it refits them.
