import { useEffect, useRef, useState } from "react";
import type { Clip } from "../../components/ClipThumb";
import { forUpload, thumbnail } from "../../images";

export const MAX_PHOTOS = 4;

export interface Photo {
  blob: Blob;
  url: string;
}

// The photos and the clip she took of the meal, each with an address the screen draws it from, given
// back once it is gone. `onThumbnail` keeps the first photo small as the meal's picture in the log.
export function usePictures(onThumbnail: (picture: string | null) => void, onUnreadable: () => void) {
  const [photos, setPhotos] = useState<Photo[]>([]);
  // At most one clip, shown as she filmed it; the server makes it small and takes its stills.
  const [clip, setClip] = useState<Clip | null>(null);
  const livePhotos = useRef(photos);
  livePhotos.current = photos;
  const liveClip = useRef(clip);
  liveClip.current = clip;

  useEffect(
    () => () =>
      [...livePhotos.current, ...(liveClip.current ? [liveClip.current] : [])].forEach((photo) =>
        URL.revokeObjectURL(photo.url),
      ),
    [],
  );

  // Photos from the gallery and from the camera go the same way: shrunk for the upload.
  async function addPhotos(picked: Blob[]) {
    const files = picked.slice(0, MAX_PHOTOS - photos.length);
    try {
      const blobs = await Promise.all(files.map(forUpload));
      if (photos.length === 0 && blobs.length > 0) {
        onThumbnail(await thumbnail(blobs[0]));
      }
      setPhotos((current) => [...current, ...blobs.map((blob) => ({ blob, url: URL.createObjectURL(blob) }))]);
    } catch {
      onUnreadable();
    }
  }

  function removePhoto(photo: Photo) {
    URL.revokeObjectURL(photo.url);
    const rest = photos.filter((other) => other !== photo);
    setPhotos(rest);
    if (photo === photos[0]) {
      void (rest[0] ? thumbnail(rest[0].blob) : Promise.resolve(null)).then(onThumbnail);
    }
  }

  function addClip(file: File, seconds?: number) {
    if (clip) {
      URL.revokeObjectURL(clip.url);
    }
    setClip({ blob: file, url: URL.createObjectURL(file), seconds });
  }

  function timeClip(seconds: number) {
    setClip((current) => current && { ...current, seconds });
  }

  function removeClip() {
    if (clip) {
      URL.revokeObjectURL(clip.url);
    }
    setClip(null);
  }

  function clear() {
    photos.forEach((photo) => URL.revokeObjectURL(photo.url));
    setPhotos([]);
    removeClip();
  }

  return { photos, clip, any: photos.length > 0 || clip !== null, addPhotos, removePhoto, addClip, timeClip, removeClip, clear };
}

export type Pictures = ReturnType<typeof usePictures>;
