import { useEffect, useRef, useState } from "react";
import { api } from "../api";
import { CameraButton, CameraFallbackNote } from "../components/Camera";
import { ClipThumb, type Clip } from "../components/ClipThumb";
import { GalleryButton } from "../components/GalleryButton";
import { Icon } from "../components/Icon";
import { Sheet } from "../components/Sheet";
import { foodEstimateFailureMessage } from "../errors";
import { forUpload } from "../images";
import { useSettings } from "../settings";
import type { EstimatedFood } from "../types";

// As many photos as a meal takes: more angles of one food stop adding anything.
const MAX_PHOTOS = 4;

interface Photo {
  blob: Blob;
  url: string;
}

// A food with no barcode, worked out by the model from her words, photos or a short video, as a
// meal's estimate is. The answer fills the new food's sheet, where she checks it before it is kept.
export function FoodEstimateSheet({
  onEstimated,
  onClose,
  onBack,
}: {
  onEstimated: (food: EstimatedFood) => void;
  onClose: () => void;
  onBack: () => void;
}) {
  const { t, language } = useSettings();
  const [description, setDescription] = useState("");
  const [photos, setPhotos] = useState<Photo[]>([]);
  const [clip, setClip] = useState<Clip | null>(null);
  const [running, setRunning] = useState<AbortController | null>(null);
  const [error, setError] = useState<string | null>(null);
  // What is shown, kept for the unmount: the object URLs are hers to give back, and a request still
  // running is no longer wanted once the sheet is gone.
  const held = useRef({ photos, clip, running });
  held.current = { photos, clip, running };

  useEffect(
    () => () => {
      held.current.photos.forEach((photo) => URL.revokeObjectURL(photo.url));
      if (held.current.clip) {
        URL.revokeObjectURL(held.current.clip.url);
      }
      held.current.running?.abort();
    },
    [],
  );

  async function addPhotos(picked: Blob[]) {
    try {
      const blobs = await Promise.all(picked.slice(0, MAX_PHOTOS - photos.length).map(forUpload));
      setPhotos((current) => [...current, ...blobs.map((blob) => ({ blob, url: URL.createObjectURL(blob) }))]);
    } catch {
      setError(t("errorGeneric"));
    }
  }

  function removePhoto(photo: Photo) {
    URL.revokeObjectURL(photo.url);
    setPhotos((current) => current.filter((other) => other !== photo));
  }

  function addClip(file: File, seconds?: number) {
    if (clip) {
      URL.revokeObjectURL(clip.url);
    }
    setClip({ blob: file, url: URL.createObjectURL(file), seconds });
  }

  function removeClip() {
    if (clip) {
      URL.revokeObjectURL(clip.url);
    }
    setClip(null);
  }

  async function estimate() {
    const controller = new AbortController();
    setRunning(controller);
    setError(null);
    try {
      onEstimated(
        await api.estimateFood(
          { photos: photos.map((photo) => photo.blob), clip: clip?.blob ?? null, description, language },
          controller.signal,
        ),
      );
    } catch (failure) {
      if (!controller.signal.aborted) {
        setError(foodEstimateFailureMessage(failure, t));
      }
    } finally {
      setRunning(null);
    }
  }

  const busy = running !== null;
  const given = photos.length > 0 || clip !== null || description.trim() !== "";

  return (
    <Sheet
      title={t("foodEstimateTitle")}
      onClose={onClose}
      onBack={onBack}
      footer={
        <button
          type="button"
          className="button button-primary button-big"
          disabled={busy || !given}
          onClick={() => void estimate()}
        >
          <Icon name="sparkle" />
          {busy ? t("foodEstimating") : t("foodEstimateRun")}
        </button>
      }
    >
      <div className="sheet-form">
        <p className="muted">{t("foodEstimateIntro")}</p>
        {(photos.length > 0 || clip) && (
          <ul className="photos">
            {clip && (
              <ClipThumb
                key={clip.url}
                clip={clip}
                onSeconds={(seconds) => setClip((current) => current && { ...current, seconds })}
                onRemove={removeClip}
              />
            )}
            {photos.map((photo) => (
              <li key={photo.url}>
                <img src={photo.url} alt="" />
                <button
                  type="button"
                  className="photo-remove"
                  aria-label={t("removePhoto")}
                  disabled={busy}
                  onClick={() => removePhoto(photo)}
                >
                  <Icon name="close" size={16} />
                </button>
              </li>
            ))}
          </ul>
        )}
        <div className="capture-row">
          {photos.length < MAX_PHOTOS && (
            <CameraButton
              mode="photo"
              icon="camera"
              className="button button-secondary tile-button"
              disabled={busy}
              onPhoto={(photo) => void addPhotos([photo])}
            >
              {t(photos.length === 0 ? "takePhoto" : "takeAnother")}
            </CameraButton>
          )}
          {!clip && (
            <CameraButton mode="video" icon="video" className="button button-secondary tile-button" disabled={busy} onClip={addClip}>
              <span className="tile-label">
                {t("filmPlate")}
                <small>{t("filmPlateSub")}</small>
              </span>
            </CameraButton>
          )}
          <GalleryButton
            room={MAX_PHOTOS - photos.length}
            hasClip={clip !== null}
            disabled={busy}
            onPhotos={(picked) => void addPhotos(picked)}
            onClip={addClip}
            onProblem={setError}
          />
        </div>
        <CameraFallbackNote modes={["photo", "video"]} />
        <label className="field">
          <span className="field-label">{t("describeLabel")}</span>
          <textarea
            rows={3}
            value={description}
            placeholder={t("foodEstimatePlaceholder")}
            disabled={busy}
            onChange={(event) => setDescription(event.target.value)}
          />
        </label>
        {error && (
          <p className="notice notice-error" role="alert">
            <Icon name="alert" size={18} /> <span>{error}</span>
          </p>
        )}
      </div>
    </Sheet>
  );
}
