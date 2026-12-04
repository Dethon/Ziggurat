import { CLIP_LIMIT_MS } from "./recording";

// What she picks from her gallery, sorted the way the server will judge it, so a clip it would refuse
// is said before minutes of uploading rather than after them.

// The heaviest clip the server reads (McpServerSugary's Uploads:MaxClipBytes).
export const CLIP_MAX_BYTES = 200 * 1024 * 1024;

// The longest clip the server takes: twenty seconds, and the half second a phone runs over by, which
// it cuts (ClipProcessor.Grace). A video from the gallery was filmed for anything, so it is often longer.
const CLIP_MAX_SECONDS = CLIP_LIMIT_MS / 1000 + 0.5;

export type GalleryProblem = "oneClip" | "clipTooLarge" | "clipTooLong";

export interface GalleryPick {
  photos: File[];
  clip: File | null;
  problem: GalleryProblem | null;
}

const isPhoto = (file: File) => file.type.startsWith("image/");
const isVideo = (file: File) => file.type.startsWith("video/");

// Photos up to the room left, and one clip where there is none yet; whatever is left out is said.
export function sortGallery(
  files: readonly File[],
  { room, hasClip, clips = true }: { room: number; hasClip: boolean; clips?: boolean },
): GalleryPick {
  const photos = files.filter(isPhoto).slice(0, Math.max(room, 0));
  const videos = clips ? files.filter(isVideo) : [];
  const first = hasClip ? null : (videos[0] ?? null);
  if (first && first.size > CLIP_MAX_BYTES) {
    return { photos, clip: null, problem: "clipTooLarge" };
  }
  return { photos, clip: first, problem: videos.length > (first ? 1 : 0) ? "oneClip" : null };
}

// A length the phone did not say is the server's to judge.
export function clipTooLong(seconds: number | null): boolean {
  return seconds !== null && seconds > CLIP_MAX_SECONDS;
}

// How long a video runs, read from the file as the browser sees it; null where it cannot tell.
export function clipSeconds(file: Blob): Promise<number | null> {
  return new Promise((resolve) => {
    const video = document.createElement("video");
    const url = URL.createObjectURL(file);
    const done = (seconds: number | null) => {
      URL.revokeObjectURL(url);
      resolve(seconds);
    };
    video.preload = "metadata";
    video.muted = true;
    video.onloadedmetadata = () =>
      done(Number.isFinite(video.duration) && video.duration > 0 ? video.duration : null);
    video.onerror = () => done(null);
    video.src = url;
  });
}
