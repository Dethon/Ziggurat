import { useState } from "react";
import { api } from "../../api";
import { useConfirm } from "../../components/Confirm";
import { Fold } from "../../components/Fold";
import { Icon } from "../../components/Icon";
import { glucoseErrorMessage, linkFailureText } from "../../glucose";
import { useSettings } from "../../settings";
import { useToast } from "../../toast";
import type { GlucoseLink, GlucoseNow } from "../../types";
import { LinkForm } from "./LinkForm";
import { RangeForm } from "./RangeForm";
import { when } from "./when";

// The account her readings come from: the form while there is none (or its password was refused),
// a choice where it follows several people, and otherwise its state, folded over how she reads glucose
// and a way out.
export function LinkCard({ now, onChanged }: { now: GlucoseNow; onChanged: () => void }) {
  const { t } = useSettings();
  const toast = useToast();
  const [confirm, confirming] = useConfirm();
  const [error, setError] = useState<string | null>(null);
  const [relinking, setRelinking] = useState(false);
  const link = now.link;

  async function choose(patientId: string) {
    setError(null);
    try {
      await api.chooseGlucoseConnection(patientId);
      onChanged();
    } catch (failure) {
      setError(glucoseErrorMessage(failure, t));
    }
  }

  async function unlink() {
    if (!(await confirm({ title: t("glucoseUnlinkTitle"), body: t("glucoseUnlinkBody"), confirm: t("glucoseUnlink") }))) {
      return;
    }
    try {
      await api.unlinkGlucose();
      toast({ text: t("glucoseUnlinked") });
      onChanged();
    } catch (failure) {
      setError(glucoseErrorMessage(failure, t));
    }
  }

  // A password refused, or one this server can no longer open: either way she types it again.
  const refused = link?.lastFailure === "credentials-refused" || link?.lastFailure === "credentials-unreadable";

  // Linked and nothing asked of her: folded to whom it reads and whether it works, everywhere and
  // until she opens it; linking again, her unit and range, and unlinking are the tap away.
  if (link && link.patientId !== null && !refused) {
    return (
      <Fold id="glucose-sensor" className="glucose-sensor" title={t("glucoseLinkTitle")} start="folded" lede={<LinkState link={link} brief />}>
        <span className="item-meta">{link.email}</span>
        {link.lastFailure && (
          <p className="notice notice-caution">
            <Icon name="alert" size={18} />
            <span>{linkFailureText(link.lastFailure, t)}</span>
          </p>
        )}
        {error && (
          <p className="notice notice-error" role="alert">
            <Icon name="alert" size={18} /> <span>{error}</span>
          </p>
        )}
        {relinking && now.canLink ? (
          <LinkForm email={link.email} onLinked={() => {
            setRelinking(false);
            onChanged();
          }} />
        ) : (
          now.canLink && (
            <button type="button" className="button button-quiet" onClick={() => setRelinking(true)}>
              <Icon name="restart" size={20} />
              {t("glucoseRelink")}
            </button>
          )
        )}
        <RangeForm key={`${link.unit}:${link.targetLow}:${link.targetHigh}`} link={link} onSaved={onChanged} />
        <button type="button" className="button button-quiet danger" onClick={() => void unlink()}>
          <Icon name="trash" size={20} />
          {t("glucoseUnlink")}
        </button>
        {confirming}
      </Fold>
    );
  }

  return (
    <section className="card setting" aria-labelledby="glucose-link-title">
      <div>
        <h2 id="glucose-link-title">{t("glucoseLinkTitle")}</h2>
        {!link && <p className="muted small">{t("glucoseLinkIntro")}</p>}
      </div>
      {error && (
        <p className="notice notice-error" role="alert">
          <Icon name="alert" size={18} /> <span>{error}</span>
        </p>
      )}

      {!link && !now.canLink && (
        <p className="notice">
          <Icon name="info" size={18} />
          <span>{now.reading ? `${t("glucoseLinkingOffNote")} ${t("linkingOff")}` : t("linkingOff")}</span>
        </p>
      )}
      {!link && now.canLink && <LinkForm onLinked={onChanged} />}

      {link && link.patientId === null && (
        <div className="glucose-choose">
          <h3 className="field-label">{t("glucoseChooseTitle")}</h3>
          <p className="muted small">{t("glucoseChooseHint")}</p>
          <ul className="rows">
            {link.connections.map((connection) => (
              <li key={connection.patientId}>
                <button type="button" className="row-link glucose-connection" onClick={() => void choose(connection.patientId)}>
                  <Icon name="person" />
                  <span>{connection.name}</span>
                  <Icon name="chevronRight" size={20} />
                </button>
              </li>
            ))}
          </ul>
        </div>
      )}

      {link && link.patientId !== null && (
        <>
          <div className="glucose-linked">
            <LinkState link={link} />
            <span className="item-meta">{link.email}</span>
          </div>
          {(refused || relinking) && now.canLink ? (
            <LinkForm email={link.email} onLinked={() => {
              setRelinking(false);
              onChanged();
            }} />
          ) : (
            now.canLink && (
              <button type="button" className="button button-quiet" onClick={() => setRelinking(true)}>
                <Icon name="restart" size={20} />
                {t("glucoseRelink")}
              </button>
            )
          )}
          <RangeForm key={`${link.unit}:${link.targetLow}:${link.targetHigh}`} link={link} onSaved={onChanged} />
        </>
      )}

      {link && (
        <button type="button" className="button button-quiet danger" onClick={() => void unlink()}>
          <Icon name="trash" size={20} />
          {t("glucoseUnlink")}
        </button>
      )}
      {confirming}
    </section>
  );
}

// Whom her link reads and whether it works. `brief` is all her sensor says while folded: since when it
// fails, never why, which the reading's own card already says beside it.
function LinkState({ link, brief = false }: { link: GlucoseLink; brief?: boolean }) {
  const { t, language } = useSettings();
  return (
    <>
      <span className="item-name">{t("glucoseLinkedAs", { name: link.name ?? link.email })}</span>
      {link.lastFailure && brief ? (
        <span className="item-meta glucose-link-failing glucose-link-brief">
          <Icon name="alert" size={16} />{" "}
          {link.failingSince
            ? t("glucoseFailingSince", { time: when(link.failingSince, language) })
            : t("glucoseLinkNotWorking")}
        </span>
      ) : link.lastFailure ? (
        <span className="item-meta glucose-link-failing">
          {link.failingSince && `${t("glucoseFailingSince", { time: when(link.failingSince, language) })} `}
          {linkFailureText(link.lastFailure, t)}
        </span>
      ) : (
        <span className="item-meta glucose-link-ok">
          <Icon name="checkCircle" size={16} /> {t("glucoseLinkWorking")}
        </span>
      )}
    </>
  );
}
