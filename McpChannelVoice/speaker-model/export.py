"""Build stage only: the published ReDimNet2+ checkpoint as the ONNX the hub runs, audio in and voice out, so that
the hub computes no features of its own.

    python export.py <redimnet2-plus dir> <out file>

It is run against the torch model it came from before the build goes on: a wrong export scores voices like any other.
"""
import sys

import numpy as np
import onnxruntime as ort
import torch

# ReDimNet2-B6 as redimnet2-plus trained it. Its checkpoint holds weights alone.
B6 = dict(
    F=72, C=64, out_channels=224, block_1d_type="conv+att", block_2d_type="basic_resnet", causal="none",
    compress_tconvs=True, fm_weigthing_type="NC", group_divisor=1, return_2d_output=True, spec_in_channels=1,
    stages_setup=[
        [[1, 1], 3, 3, [[3, 3]], 64], [[2, 1], 4, 2, [[3, 3]], 64], [[1, 2], 5, 2, [[3, 3]], 48],
        [[2, 1], 5, 1, [[3, 3]], 48], [[1, 2], 4, 0.75, [[3, 3]], 32], [[2, 1], 3, 0.5, [[3, 3]], 24]],
    embed_dim=192, emb_bn=False, global_context_att=True, pooling_func="ASTP",
    feat_type="tf", hop_length=160, spec_params=dict(do_preemph=True, do_spec_aug=False, norm_signal=True))


class FromAudio(torch.nn.Module):
    def __init__(self, model):
        super().__init__()
        self.model = model

    def forward(self, audio):
        return torch.nn.functional.normalize(self.model(self.model.spec(audio)), dim=1)


def load(directory):
    sys.path.append(directory)
    from asv.models.redimnet2_vendor.layers.redim_structural import weigth1d
    from asv.models.redimnet2_vendor.redimnet2 import ReDimNet2Wrap

    model = ReDimNet2Wrap(**B6)
    weights = torch.load(f"{directory}/checkpoint.bin", map_location="cpu", weights_only=True)
    prefix = "_orig_mod.encoder.model."
    own = {k[len(prefix):]: v for k, v in weights.items() if k.startswith(prefix)}
    # The frontend has no weights in there: it is computed from the settings above.
    missing, unexpected = model.load_state_dict(own, strict=False)
    if unexpected or any(not k.startswith("spec.") for k in missing):
        raise SystemExit(f"the checkpoint does not fit its model: missing {missing[:5]}, unexpected {unexpected[:5]}")
    for module in model.modules():
        if isinstance(module, weigth1d):
            module.sequential = True  # their own setting for an export: the other way holds every stage at once
    return FromAudio(model).eval()


def speechlike(seconds, seed):
    t = np.arange(int(16000 * seconds)) / 16000
    pitch = np.sin(2 * np.pi * (140 + 40 * np.sin(np.pi * t)) * t) * (np.sin(2 * np.pi * 3 * t) > -.5)
    return (.3 * pitch + .05 * np.random.default_rng(seed).normal(size=len(t))).astype(np.float32)[None]


def main(directory, out):
    model = load(directory)
    with torch.no_grad():
        torch.onnx.export(model, (torch.from_numpy(speechlike(2, 1)),), out, opset_version=17, dynamo=False,
                          input_names=["audio"], output_names=["voice"], dynamic_axes={"audio": {1: "t"}})
        session = ort.InferenceSession(out, providers=["CPUExecutionProvider"])
        # Of lengths the trace never saw, the shortest a word on its own.
        for seconds in (.6, 3.3, 11):
            audio = speechlike(seconds, 2)
            ours, theirs = session.run(None, {"audio": audio})[0][0], model(torch.from_numpy(audio))[0].numpy()
            print(f"{seconds} s: cosine to torch {ours @ theirs:.6f}")
            if not ours @ theirs > .9999:
                raise SystemExit("the export does not answer as the model it came from")


if __name__ == "__main__":
    main(*sys.argv[1:3])
