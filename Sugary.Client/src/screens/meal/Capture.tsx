import { CameraButton, CameraFallbackNote } from "../../components/Camera";
import { ClipThumb } from "../../components/ClipThumb";
import { GalleryButton } from "../../components/GalleryButton";
import { Icon } from "../../components/Icon";
import { useSettings } from "../../settings";
import { MAX_PHOTOS, type Pictures } from "./pictures";

// What the model is asked about: her photos or clip of the plate, and her words. `hinted` says how it
// works, before anything is in.
export function Capture({
  pictures,
  hinted,
  description,
  onDescribe,
  onProblem,
}: {
  pictures: Pictures;
  hinted: boolean;
  description: string;
  onDescribe: (description: string) => void;
  onProblem: (problem: string) => void;
}) {
  const { t } = useSettings();
  const { photos, clip, any, addPhotos, removePhoto, addClip, timeClip, removeClip } = pictures;
  return (
    <section className="capture" aria-label={t("captureTitle")}>
      {hinted && <p className="muted">{t("captureHint")}</p>}

      {any && (
        <ul className="photos">
          {clip && <ClipThumb key={clip.url} clip={clip} onSeconds={timeClip} onRemove={removeClip} />}
          {photos.map((photo) => (
            <li key={photo.url}>
              <img src={photo.url} alt="" />
              <button type="button" className="photo-remove" aria-label={t("removePhoto")} onClick={() => removePhoto(photo)}>
                <Icon name="close" size={16} />
              </button>
            </li>
          ))}
        </ul>
      )}

      {!any && (
        <CameraButton
          mode="photo"
          icon="camera"
          className="button button-primary capture-hero"
          onPhoto={(photo) => void addPhotos([photo])}
        >
          {t("takePhoto")}
        </CameraButton>
      )}

      <div className="capture-row">
        {any && photos.length < MAX_PHOTOS && (
          <CameraButton
            mode="photo"
            icon="camera"
            className="button button-secondary tile-button"
            onPhoto={(photo) => void addPhotos([photo])}
          >
            {t("takeAnother")}
          </CameraButton>
        )}
        {!clip && (
          <CameraButton mode="video" icon="video" className="button button-secondary tile-button" onClip={addClip}>
            <span className="tile-label">
              {t("filmPlate")}
              <small>{t("filmPlateSub")}</small>
            </span>
          </CameraButton>
        )}
        <GalleryButton
          room={MAX_PHOTOS - photos.length}
          hasClip={clip !== null}
          onPhotos={(picked) => void addPhotos(picked)}
          onClip={addClip}
          onProblem={onProblem}
        />
      </div>
      <CameraFallbackNote modes={["photo", "video"]} />

      <label className="field">
        <span className="field-label">{t("describeLabel")}</span>
        <textarea
          rows={2}
          value={description}
          placeholder={t("describePlaceholder")}
          onChange={(event) => onDescribe(event.target.value)}
        />
      </label>
    </section>
  );
}
