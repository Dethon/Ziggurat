import type { ChangeEvent } from "react";
import { clipSeconds, clipTooLong, sortGallery } from "../gallery";
import { useSettings } from "../settings";
import { Icon } from "./Icon";

// Photos, and a video where one is asked for, picked from the phone's gallery rather than taken: the
// camera buttons' other half. A video the server would refuse is said here, before it is uploaded.
export function GalleryButton({
  room,
  hasClip = false,
  clips = true,
  className = "button button-secondary tile-button",
  disabled,
  onPhotos,
  onClip,
  onProblem,
}: {
  // How many more photos may be added.
  room: number;
  // Whether a clip is already there; a second one is not taken.
  hasClip?: boolean;
  // Whether a video may be picked at all.
  clips?: boolean;
  className?: string;
  disabled?: boolean;
  onPhotos: (photos: File[]) => void;
  onClip?: (clip: File, seconds?: number) => void;
  onProblem: (message: string) => void;
}) {
  const { t } = useSettings();
  const takesClip = clips && !hasClip && onClip !== undefined;
  const takesPhotos = room > 0;
  if (!takesClip && !takesPhotos) {
    return null;
  }
  const accept = [takesPhotos && "image/*", takesClip && "video/*"].filter(Boolean).join(",");

  async function picked(event: ChangeEvent<HTMLInputElement>) {
    const files = [...(event.target.files ?? [])];
    event.target.value = "";
    const pick = sortGallery(files, { room, hasClip, clips: takesClip });
    if (pick.photos.length > 0) {
      onPhotos(pick.photos);
    }
    if (pick.problem === "clipTooLarge") {
      onProblem(t("galleryClipTooLarge"));
    }
    if (pick.clip) {
      const seconds = await clipSeconds(pick.clip);
      if (clipTooLong(seconds)) {
        onProblem(t("galleryClipTooLong", { s: Math.round(seconds!) }));
        return;
      }
      onClip?.(pick.clip, seconds === null ? undefined : Math.round(seconds));
    }
    if (pick.problem === "oneClip") {
      onProblem(t("galleryOneClip"));
    }
  }

  return (
    <label className={[className, disabled && "disabled"].filter(Boolean).join(" ")}>
      <Icon name="image" />
      {t("fromGallery")}
      <input type="file" accept={accept} multiple={room > 1 || takesClip} hidden disabled={disabled} onChange={(event) => void picked(event)} />
    </label>
  );
}
