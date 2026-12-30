"""Build stage only: turns PS4's published checkpoint into the ONNX the service runs, so the image that serves it
carries no torch.

    python export.py <ps4 dir> <out dir>

  separator.onnx  a mixture's spectrum + whose voice -> that voice's spectrum (BSRNN)
  target.onnx     an enrolment's power spectrum -> whose voice, as the separator is told it (ECAPA-TDNN)

Both are run against the torch model before the build goes on: a wrong export answers with audio like any other, and
nothing downstream could tell.
"""
import sys
from pathlib import Path

import numpy as np
import onnxruntime as ort
import torch

import spectrum

TOLERANCE = 2e-3  # measured: below 1e-5

class Separator(torch.nn.Module):
    """BSRNN.forward between its STFT and its inverse, in real arithmetic: the exporter has no complex."""

    def __init__(self, model):
        super().__init__()
        self.model = model

    def forward(self, real, imag, voice):
        bands = self.model.band_width
        edges = np.cumsum([0, *bands]).tolist()
        both = torch.stack([real, imag], 1)
        features = torch.stack([
            norm(both[:, :, a:b].reshape(1, 2 * width, -1))
            for norm, a, b, width in zip(self.model.BN, edges, edges[1:], bands)], 1)
        separated = self.model.separator(
            features, voice.unsqueeze(1).unsqueeze(3), torch.tensor(1))
        reals, imags = [], []
        for i, (a, b, width) in enumerate(zip(edges, edges[1:], bands)):
            out = self.model.mask[i](separated[:, i]).view(1, 2, 2, width, -1)
            mask = out[:, 0] * torch.sigmoid(out[:, 1])
            reals.append(real[:, a:b] * mask[:, 0] - imag[:, a:b] * mask[:, 1])
            imags.append(real[:, a:b] * mask[:, 1] + imag[:, a:b] * mask[:, 0])
        return torch.cat(reals, 1), torch.cat(imags, 1)


class Target(torch.nn.Module):
    """What BSRNN.forward does to its enrolment, from the power spectrum on."""

    def __init__(self, model):
        super().__init__()
        self.ecapa = model.spk_model
        self.register_buffer("mel", model.spk_encoder.mel_scale.fb.T.clone())

    def forward(self, power):
        log = (self.mel @ power + 1e-8).log()
        return self.ecapa((log - log.mean(-1, keepdim=True)).permute(0, 2, 1))[-1]


def load(directory):
    sys.path.append(str(directory))
    import inference

    model = inference.build_model(torch.device("cpu"))
    weights = torch.load(directory / "checkpoint.pt", map_location="cpu", weights_only=True)["model"]
    # Their loader is lenient, and a half-loaded separator still answers with audio.
    model.load_state_dict(weights, strict=True)
    return model.eval()


def export(model, args, path, inputs, outputs, axes):
    with torch.no_grad():
        torch.onnx.export(model, args, str(path), opset_version=17, input_names=inputs, output_names=outputs,
                          dynamic_axes=axes, dynamo=False)
    return ort.InferenceSession(str(path), providers=["CPUExecutionProvider"])


def speechlike(seconds, seed):
    t = np.arange(int(16000 * seconds)) / 16000
    pitch = np.sin(2 * np.pi * (140 + 40 * np.sin(np.pi * t)) * t) * (np.sin(2 * np.pi * 3 * t) > -.5)
    return (.3 * pitch + .05 * np.random.default_rng(seed).normal(size=len(t))).astype(np.float32)


def main(directory, out):
    out.mkdir(parents=True, exist_ok=True)
    ps4 = load(directory)
    # The trace is of one length and the check of another, so that what the trace fixed shows here.
    traced, mixture = speechlike(2, 1), speechlike(3.3, 2)
    enrolments = [speechlike(4.1, 3), speechlike(4.1, 4)[::-1].copy()]

    power = lambda audio: spectrum.power(audio)[None]
    target = export(Target(ps4), (torch.from_numpy(power(traced)),), out / "target.onnx",
                    ["power"], ["voice"], {"power": {2: "t"}})
    voices = [target.run(None, {"power": power(e)})[0] for e in enrolments]

    real, imag = spectrum.stft(traced)
    separator = export(Separator(ps4), tuple(torch.from_numpy(x) for x in (real[None], imag[None], voices[0])),
                       out / "separator.onnx", ["real", "imag", "voice"], ["real_out", "imag_out"],
                       {name: {2: "t"} for name in ("real", "imag", "real_out", "imag_out")})
    real, imag = spectrum.stft(mixture)
    for enrolment, voice in zip(enrolments, voices):
        kept = separator.run(None, {"real": real[None], "imag": imag[None], "voice": voice})
        ours = spectrum.istft(kept[0][0], kept[1][0], len(mixture))
        with torch.no_grad():
            theirs = ps4(torch.from_numpy(mixture)[None], torch.from_numpy(enrolment)[None])[0][0].numpy()
        worst = float(np.abs(ours - theirs).max() / np.abs(theirs).max())
        print(f"extraction differs from torch's by {worst:.2g} of its peak")
        if not worst < TOLERANCE:
            raise SystemExit("the export does not answer as the model it came from")


if __name__ == "__main__":
    main(*(Path(a) for a in sys.argv[1:3]))
