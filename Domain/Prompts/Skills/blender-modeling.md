---
name: blender-modeling
description: Making or reworking a 3D model with Blender in the sandbox — a figure, a character, a prop, a machine, a whole scene — from pictures of it or from words, and every later correction of one ("make a model in blender that looks like these photos", "the hands look wrong", "the back should be flatter"). Not for converting, measuring or only rendering a model somebody already made. The order of work, bodies built bare and neutral first, the clay turnaround, the checks, handing over the .blend.
description-budget: 125
# What one figure delivered 26 times taught (2026-12-23 to 28, 8,194 calls, 48 corrections by the person;
# the counts are approximate and overlap): 11 of the corrections were of a side, a back or a 45° view that
# had not been shown or judged, 7 of a body wrong under its clothes or its pose, 6 of a proportion. No
# geometry check looks for any of them. So the body teaches the order that finds those before the person
# does, and only the facts about Blender that cost a delivery or hours; how to write bpy it leaves out.
# That conversation wrote 642 scripts, what it looked, compared, checked and shrank with made anew for each
# version: that part is the image's `modelkit` now (McpServerSandbox/modelkit), and the body names its commands.
# It also called its own work finished over hands, feet and a second figure still crude, hence the review by
# a worker told nothing of the work; what that is worth is not yet measured.
# What a ring loses under Subdivision is geometry, not a setting: (4 + 2 cos(360°/n)) / 6 of its radius is left
# (measured the same in Blender 5.3.1 for 6 to 24 points, 2026-12-30).
# Read once by a conversation that models. Raised from 1,750 for what the file is for, the kit's commands
# and the review (measured 2,006 on 2026-12-28); the recipes the kit took over left the body.
# From 2,050 for holding a correction against the version before it (suggested to the user, 2026-12-30): the
# kit could show the last version and nothing said to judge by it or to go back. What it is worth is not measured.
body-budget: 2350
served-by: mcp-sandbox
claims:
# The trigger claim: a request of this kind loads the skill.
- blender-modeling.loads-for-a-model: A request to make or rework a 3D model loads the blender-modeling skill before anything is built.
- blender-modeling.looked-at-before-it-is-shown: A model is rendered and the picture read before its file is shown to the person.
- blender-modeling.bare-neutral-body-first: A figure's body is built bare, whole and in a neutral pose, and approved from all sides, before it is posed and dressed.
- blender-modeling.reviewed-by-fresh-eyes: A model past a simple prop is judged, before it is shown, by a worker given the pictures and what the thing should be, and nothing of how or why it was made so.
- blender-modeling.a-worse-correction-is-undone: A correction is held against the version before it, and one that made the model worse is gone back from, not patched.
- blender-modeling.opens-as-it-renders: The delivered file shows in the viewport the lights and objects its render shows.
---

The person will open the file, orbit it, hide the clothes and the scenery, and pose it. Build it and look at it the way they will. The `sandbox` skill has how commands run and what is installed; load it too.

`modelkit` is installed to look at, measure and pack a .blend: `sheet`, `fit`, `compare`, `check` and `pack`, each with `--help`. `--only` takes objects or collections by name. Write no script of your own for what it does; one that needs more has it as `import modelkit` inside Blender.

### The order of work

Each stage is fitted to the one before it, so a mistake left in an early stage is paid for again in every later one. A stage is done when its review (below) names nothing a person would ask to have corrected; what is left over goes in `notes.md`, and you go on.

1. **Read the references.** Settle first what the file is for, from what was asked: a picture, a model to open and pose, an animation, a game, a print. That says what it must hold: a print closed walls with thickness, a game a triangle budget and packed UVs, a model that moves loops of edges round its joints, eyes and mouth. Then enlarge every region of every picture. In `notes.md`, list the parts and, for each, the pictures that show it, what it touches, what passes in front of it and behind, and what no picture shows and you will infer. Left and right are the subject's own. Measure proportions off the pictures as ratios (heads of height, foot to head, upper arm to forearm, ribcage to waist, a finger's width to its length) and hold them to real anatomy wherever the style does not depart from it on purpose.
2. **Fit a camera to each picture** with `modelkit fit`, from landmarks on rigid parts at different depths. It says how far off each landmark is: one far worse than the rest is misplaced, in the picture or in the model. One shape has to satisfy every camera at once: a camera moved until a part lines up hides that the part is wrong.
3. **Block out everything**, secondary figures and base included, at one rough level, and settle sizes and positions there. Then detail the parts, the worst first.
4. **Bodies: bare, then posed, then dressed.**
   - Build the whole body bare and neutral, arms down: joint centres and bone lengths first, left equal to right, then ribcage and pelvis, then muscle and soft tissue, as one continuous mesh from the neck to the fingertips and toes. Do the same for a body that clothes or scenery will cover, because what covers it takes its shape.
   - Pose it by turning joints within a human range, bone lengths and trunk unchanged. A hand that falls short is an angle, a collarbone or a proportion to correct, never a longer arm or a chest moved out of its way.
   - Then fit clothes, straps and hair over the posed surface.
   - A head is a skull with sockets: the eyes sit inside, behind lids with thickness, and the mouth is a cavity. A stylised face still has a profile.
5. **Machines, props and wreckage.** Every piece is attached to something. Damage is in the material: a sheet with thickness that bends, splits through and peels, not a whole beam with spikes added.
6. **Materials and lights last.** All of one skin has one material and the same lights: a part with its own material or its own light links comes out another colour.

### Shaping a surface

- A body reads best from rings of quads lofted along the bones under a Subdivision modifier. It pulls the surface inside its rings (an 8-point ring loses 10% of its radius, a 12-point one 4%): measure the subdivided surface, not the cage, and widen the rings. Whatever a form is made with, keep the vertex order between passes, so what was fitted to the surface can follow it. Primitives fused by a voxel remesh are for the blockout.
- Reshape a form over its whole extent and fade out well past the fault. A patch the size of the fault leaves a ridge or a groove at its edge.
- Where the amount is a matter of taste (rounder, narrower, less prominent), render three amounts from one camera and choose. "Tone it down" is part of the way back.

### The turnaround

`modelkit sheet` draws the part **alone**, in matt clay: eight sides, above, below, and front and back under a low light that shows ridges front light hides. For a body, first neutral and bare (`--rest` puts an armature back in its rest pose), then posed, then dressed.

Read the sheet and write down every fault before you correct one. Look hardest where forms meet: neck, shoulder and armpit, hip and thigh, the back of the knee, wrist, heel, the corners of the mouth. The angles of the references are the ones you have already fitted; the faults people find are at the sides and the back. Judge shape in clay, because a highlight changes how wide a part looks.

`modelkit compare` puts the picture, the model's outline drawn on it and the model side by side through the fitted camera, with an earlier version if you name one. It says how much of the two outlines is shared (cut the subject out of a busy background yourself and give it as `--mask`) and, with `--marks`, how far off each landmark is. For that a landmark's `at` names a point of the model, such as `Body/chin` for a vertex group: coordinates do not move when the model does. A close outline proves that view and no other.

### The review

You see what you meant to make. Before a stage is done, and before each delivery, have a worker look, unless the thing is a simple prop. It changes nothing. Give it the paths of the reference pictures and of the sheets, what the thing is and its style, and what stage this is; leave out what you changed, what you think of it and what you already know is wrong. Ask for every fault, the worst first, each with its view, its place, and how it differs from the reference or from real anatomy. Start a new worker each time: one that has seen the last version looks for what it named.

Find each fault in the sheet yourself, then correct it or write in `notes.md` why it stays. When two reviews in a row find only trifles, the stage is done.

### Better or worse than before

Save each correction as a version of its own and hold it against the one before: `modelkit compare` with `--before`, through every fitted camera, once the model stands as in the pictures; and the two clay sheets. If it is worse, in the place you corrected or in another, go back to the version before and correct it another way: a patch over a wrong correction leaves two faults. The numbers warn, they do not decide. They know nothing of a face, a chest or a side no picture shows, and a model fitted to them alone is right in the pictures and wrong all round. Where only a number is worse and the sheet is better, keep it, and say why in `notes.md`.

### Checks by number

`modelkit check` on the saved file names holes, faces turned the wrong way, surfaces that cross themselves or one another, loose pieces, and what the render has and the viewport hides. `--mirror` measures a neutral body's left against its right, and `--before` with the last version shows that nothing outside the request moved. Which crossings are meant is yours to say. These find breakage. Only looking says that a shoulder looks human.

### Handing over

- Show the clay turnaround of the blockout and of the neutral body as soon as each exists: a correction there costs minutes.
- Reopen the saved file as the person will. Every light and object the render uses is on in the viewport too, or Rendered view is black where F12 is not, and every texture is packed; `modelkit check` lists what is not. Leave a named camera and a collection for each part.
- A file over the size limit of a shown file goes through `modelkit pack`, well under what `compress=True` writes, and Blender opens it as it is.
- With the .blend, show one sheet: reference, before, after. Say what you inferred and which parts are still rough. It is finished when every part on the list has been compared.

### A correction from the person

It names what they see, not the cause. A chest that looks stretched can be arms that are too long, over a ribcage that is too narrow. Go back to the earliest stage that is wrong and rebuild from there; a second correction of the same place means the stage under it is wrong. Look for the same fault on the other side and in the parts like it, and leave the rest as it was. One that arrives while you work joins the pass you are in.

### Working files

- Each part has one script, kept from pass to pass: only the .blend carries a version number, and one the person has been shown is never overwritten. After the first delivery the saved .blend is the source, opened and changed.
- `notes.md` also holds units, axes, cameras, bone lengths, what the person decided and the next step, so a turn cut off or a conversation compacted goes on from it.
- Clay for shape, EEVEE for materials, Cycles for the final pictures. Run one Blender at a time: a full scene can take all the memory the sandbox has, and the run ends with exit 137, so hide what a close-up does not show.
- An armature with plain weights is enough to pose. Corrective shapes and pose libraries are for a figure the person asked to move, once the body is approved: every later change to it refits them.
