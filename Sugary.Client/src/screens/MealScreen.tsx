import { useEffect, useRef, useState, type RefObject } from "react";
import { api } from "../api";
import { ActionBar } from "../components/ActionBar";
import { shownTotal, toMealItem } from "../carbs";
import { useConfirm } from "../components/Confirm";
import { Icon } from "../components/Icon";
import { Drip, Slice } from "../components/Illustrations";
import { Wordmark } from "../components/Wordmark";
import { PortionSheet } from "../components/PortionSheet";
import { axisEnd, TotalCard } from "../components/TotalCard";
import { MAX_UNITS, readUnits } from "../dose";
import { reduce, useDraft, type DraftAction } from "../draft";
import { errorMessage } from "../errors";
import { estimateDraft } from "../estimate";
import type { StringKey } from "../i18n";
import { footerAction, type FooterAction } from "../meal";
import { useSettings } from "../settings";
import type { DraftItem, Food, Question } from "../types";
import { AmountSheet, FoodsSheet } from "./FoodsSheet";
import { ManualSheet } from "./ManualSheet";
import { Correction, OpenQuestions, SentAnswers } from "./meal/Answers";
import { Capture } from "./meal/Capture";
import { InsulinTaken } from "./meal/InsulinTaken";
import { OtherWays, Usuals, type WaySheet } from "./meal/OtherWays";
import { usePictures } from "./meal/pictures";
import { Plate } from "./meal/Plate";
import { PackagedSheet } from "./PackagedSheet";

// What the footer says for each action, and the quiet way out it offers beside it.
const ACTIONS: Record<FooterAction, { primary: StringKey; secondary?: StringKey; pending?: StringKey }> = {
  estimate: { primary: "estimate", secondary: "saveWithoutEstimate" },
  retry: { primary: "tryAgain", secondary: "saveAsIs" },
  update: { primary: "updateWithAnswers", secondary: "saveWithoutAnswers", pending: "answersPending" },
  sendCorrection: { primary: "sendCorrection", secondary: "saveWithoutCorrection", pending: "correctionPending" },
  save: { primary: "save" },
};

// `estimates` and `labels` say whether the server answers those two actions yet; when it does not,
// the photo and description are replaced by a notice and only the other ways in remain.
export function MealScreen({
  active,
  docked = false,
  adder,
  estimates,
  labels,
  person,
  onSaved,
}: {
  // Whether the Meal tab is the one on screen; the screen stays mounted behind the others.
  active: boolean;
  // Beside the log on a wide window (styles/wide.css, main.fused): its action sits at the column's foot, so
  // the page and the toast make no room for it.
  docked?: boolean;
  // Filled in by the screen: how the Foods tab adds one of her foods to this meal.
  adder: RefObject<((item: DraftItem) => void) | null>;
  estimates: boolean;
  labels: boolean;
  // Who is signed in: the meal she has not saved is kept on the phone for her alone.
  person: string | null;
  onSaved: () => void;
}) {
  const { t, language } = useSettings();
  const [draft, dispatch] = useDraft(person);
  const [confirm, confirming] = useConfirm();
  const pictures = usePictures(
    (picture) => dispatch({ type: "thumbnail", thumbnail: picture }),
    () => setError(t("errorGeneric")),
  );
  const [running, setRunning] = useState<AbortController | null>(null);
  const [error, setError] = useState<string | null>(null);
  // The last change to an estimate on screen failed: the numbers shown are from before it.
  const [stale, setStale] = useState(false);
  const [sheet, setSheet] = useState<WaySheet | null>(null);
  const [usual, setUsual] = useState<Food | null>(null);
  const [editing, setEditing] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const [correcting, setCorrecting] = useState(false);
  const [correction, setCorrection] = useState("");
  const [unsentAnswers, setUnsentAnswers] = useState(false);
  const [foods, setFoods] = useState<Food[]>([]);
  // Every question the model has asked on this meal, kept here so an answer already sent can be
  // changed: the draft keeps only the answers, and the questions still unanswered.
  const [asked, setAsked] = useState<Record<string, Question>>({});
  const [changing, setChanging] = useState<string | null>(null);
  const questionsCard = useRef<HTMLElement>(null);

  useEffect(() => {
    adder.current = (item) => dispatch({ type: "add", item });
    return () => {
      adder.current = null;
    };
  }, [adder, dispatch]);

  useEffect(() => {
    if (draft.questions.length > 0) {
      setAsked((known) => ({ ...known, ...Object.fromEntries(draft.questions.map((q) => [q.text, q])) }));
    }
  }, [draft.questions]);

  // Her usuals follow what she uses, so they are read again whenever she comes back to the meal.
  useEffect(() => {
    if (active) {
      api.foods().then(setFoods, () => setFoods([]));
    }
  }, [active]);

  // After a reload the draft survives but the photos do not, and asking the model again
  // without them would quietly produce a worse estimate than the one on screen.
  const photosGone = draft.estimated && draft.thumbnail !== null && pictures.photos.length === 0;
  const canEstimate = pictures.any || draft.description.trim() !== "";
  const sum = shownTotal(draft.items);
  // The range bar's axis is set once for the meal and only ever grows, so it never jumps back and
  // forth as the range crosses 150 g.
  const axis = useRef(0);
  axis.current = Math.max(axis.current, axisEnd(sum.high));
  const questions = draft.estimated && !photosGone ? draft.questions : [];
  const action = running
    ? null
    : footerAction({
        items: draft.items.length,
        canEstimate: estimates && canEstimate,
        estimated: draft.estimated,
        stale: stale && !photosGone,
        unsentAnswers: unsentAnswers && !photosGone,
        unsentCorrection: draft.estimated && !photosGone && correction.trim() !== "",
      });
  const editingItem = draft.items.find((item) => item.id === editing) ?? null;
  // The rapid insulin to save with the meal: none when the field is empty, else what she typed, read.
  const insulinText = draft.insulin ?? "";
  const insulin = insulinText.trim() === "" ? null : readUnits(insulinText);
  // Answers already in a request: their questions are no longer among the open ones.
  const sentAnswers = draft.estimated
    ? Object.entries(draft.answers).filter(([text]) => !draft.questions.some((q) => q.text === text))
    : [];

  async function estimate(before?: DraftAction) {
    const asked = before ? reduce(draft, before) : draft;
    if (before) {
      dispatch(before);
    }
    if (before?.type === "correct") {
      // It is in the draft now and goes with every request until one succeeds.
      setCorrection("");
      setCorrecting(false);
    }
    const controller = new AbortController();
    setRunning(controller);
    setError(null);
    try {
      const result = await estimateDraft(
        asked,
        { photos: pictures.photos.map((photo) => photo.blob), clip: pictures.clip?.blob ?? null },
        language,
        (input) => api.estimate(input, controller.signal),
      );
      if (result.items.length === 0) {
        setError([t("noFood"), ...result.notes].join(" "));
      } else {
        dispatch({ type: "estimated", estimate: result });
        setUnsentAnswers(false);
        setStale(false);
      }
    } catch (failure) {
      if (!controller.signal.aborted) {
        setError(errorMessage(failure, t, "estimate"));
        setStale(asked.estimated && asked.items.length > 0);
      }
    } finally {
      setRunning(null);
      window.scrollTo(0, 0);
    }
  }

  async function save() {
    // Units she typed and that cannot be a dose stop the save, rather than saving the meal without them.
    if (typeof insulin === "string") {
      setError(t(insulin, { max: MAX_UNITS }));
      return;
    }
    setSaving(true);
    setError(null);
    const id = draft.id ?? crypto.randomUUID();
    dispatch({ type: "sent", id });
    try {
      await api.createMeal(
        {
          eatenAt: new Date().toISOString(),
          notes: null,
          outcome: "unknown",
          photo: draft.thumbnail,
          firstEstimate: draft.firstEstimate,
          items: draft.items.map(toMealItem),
          dose: insulin === null ? null : { units: insulin, note: null },
        },
        id,
      );
      startOver();
      // Her usuals follow what she uses: beside the log the meal never leaves the screen to read them again.
      api.foods().then(setFoods, () => {});
      onSaved();
    } catch (failure) {
      setError(errorMessage(failure, t, "save"));
    } finally {
      setSaving(false);
    }
  }

  function startOver() {
    pictures.clear();
    setError(null);
    setStale(false);
    setCorrection("");
    setCorrecting(false);
    setUnsentAnswers(false);
    setEditing(null);
    setAsked({});
    setChanging(null);
    axis.current = 0;
    dispatch({ type: "reset" });
  }

  async function askStartOver() {
    const yes = await confirm({
      title: t("discardTitle"),
      body: t("discardBody"),
      confirm: t("discardYes"),
      cancel: t("discardNo"),
    });
    if (yes) {
      startOver();
      window.scrollTo(0, 0);
    }
  }

  function runPrimary(next: FooterAction) {
    if (next === "save") {
      void save();
    } else if (next === "sendCorrection") {
      void estimate({ type: "correct", text: correction.trim() });
    } else {
      void estimate();
    }
  }

  function answer(question: string, given: string) {
    dispatch({ type: "answer", question, answer: given });
    setUnsentAnswers(true);
  }

  function add(item: DraftItem) {
    dispatch({ type: "add", item });
    setSheet(null);
    setUsual(null);
  }

  if (running) {
    return (
      <div className="screen estimating">
        {draft.thumbnail ? <img className="estimating-photo" src={draft.thumbnail} alt="" /> : <Slice />}
        <div className="spinner" aria-hidden="true" />
        <h1 className="estimating-title" role="status">
          {t("estimating")}
        </h1>
        <p className="muted">{t("estimatingHint")}</p>
        <button type="button" className="button button-secondary" onClick={() => running.abort()}>
          {t("cancel")}
        </button>
      </div>
    );
  }

  const hasMeal = draft.items.length > 0;
  const started = hasMeal || pictures.any;
  const shown = ACTIONS[action ?? "save"];

  // Taking her photos leads the screen until there is a meal, whose total leads it then; on a desktop
  // the lead stands beside the rest.
  const capture = draft.estimated ? null : estimates ? (
    <Capture
      pictures={pictures}
      hinted={!started}
      description={draft.description}
      onDescribe={(description) => dispatch({ type: "describe", description })}
      onProblem={setError}
    />
  ) : (
    <p className="notice">
      <Icon name="info" size={18} /> <span>{t("estimatesUnavailable")}</span>
    </p>
  );

  return (
    <div className="screen meal">
      <header className="screen-header">
        <div>
          {!started && <Wordmark />}
          {started ? (
            // Once a photo, a clip or a food is in, this is her meal: the wordmark steps aside and the
            // title carries the tab's plate, short enough to share its line with Start over.
            <h1 className="title-small marked">
              <Icon name="plate" size={24} />
              {t("mealDraftTitle")}
            </h1>
          ) : (
            <h1>{t("captureTitle")}</h1>
          )}
          {!started && <Drip />}
        </div>
        {started && (
          <button
            type="button"
            className="button button-quiet button-small start-over"
            aria-label={t("discard")}
            onClick={askStartOver}
          >
            <Icon name="restart" size={20} />
            <span className="start-over-label">{t("discard")}</span>
          </button>
        )}
      </header>

      {error && (
        <div className="notice notice-error" role="alert">
          <Icon name="alert" size={18} />
          <span className="notice-body">
            <span>{error}</span>
            {stale && <strong>{t("staleAfterError")}</strong>}
          </span>
        </div>
      )}

      <div className={hasMeal ? "panes panes-meal" : "panes panes-capture"}>
        <div className="pane pane-lead">
          {hasMeal ? (
            <TotalCard
              total={sum}
              axis={axis.current}
              stale={stale}
              thumbnail={draft.estimated ? draft.thumbnail : null}
              questions={questions.length}
              onJumpToQuestions={() => questionsCard.current?.scrollIntoView({ behavior: "smooth", block: "start" })}
            />
          ) : (
            capture
          )}
        </div>

        <div className="pane">
          {hasMeal && (
            <>
              <Plate items={draft.items} notes={draft.notes} onOpen={setEditing} />
              {questions.length > 0 && (
                <OpenQuestions questions={questions} answers={draft.answers} card={questionsCard} onAnswer={answer} />
              )}
              {sentAnswers.length > 0 && (
                <SentAnswers
                  answers={sentAnswers}
                  asked={asked}
                  fixed={photosGone}
                  changing={changing}
                  onChanging={setChanging}
                  onAnswer={answer}
                />
              )}
              {draft.estimated && !photosGone && (
                <Correction
                  open={correcting}
                  text={correction}
                  onOpen={() => setCorrecting(true)}
                  onChange={setCorrection}
                />
              )}
              {photosGone && <p className="muted small">{t("photosGone")}</p>}
              {capture}
            </>
          )}

          {!draft.estimated && <Usuals foods={foods} onPick={setUsual} />}
          <OtherWays started={started} labels={labels} onOpen={setSheet} />
          {hasMeal && (
            <InsulinTaken
              text={insulinText}
              problem={typeof insulin === "string" ? insulin : null}
              onChange={(text) => dispatch({ type: "insulin", text })}
            />
          )}
        </div>
      </div>

      {action && (
        <ActionBar active={active && !docked}>
          {shown.pending && (
            <p className="action-pending" role="status">
              <Icon name="alert" size={18} />
              {t(shown.pending)}
            </p>
          )}
          <div className="footer-row">
            {shown.secondary && (action !== "estimate" || hasMeal) && (
              <button type="button" className="button button-quiet" disabled={saving} onClick={() => void save()}>
                {t(shown.secondary)}
              </button>
            )}
            <button
              type="button"
              className="button button-primary button-grow"
              disabled={saving}
              onClick={() => runPrimary(action)}
            >
              {action === "save" && saving ? t("saving") : t(shown.primary)}
            </button>
          </div>
        </ActionBar>
      )}

      {editingItem && (
        <PortionSheet
          item={editingItem}
          onChange={(next) => dispatch({ type: "replace", item: next })}
          onRemove={() => {
            dispatch({ type: "remove", id: editingItem.id });
            setEditing(null);
          }}
          onClose={() => setEditing(null)}
        />
      )}
      {usual && <AmountSheet food={usual} onAdd={add} onClose={() => setUsual(null)} />}
      {confirming}
      {sheet === "foods" && <FoodsSheet labels={labels} estimates={estimates} onClose={() => setSheet(null)} onAdd={add} />}
      {sheet === "packaged" && <PackagedSheet labels={labels} onClose={() => setSheet(null)} onAdd={add} />}
      {sheet === "manual" && <ManualSheet onClose={() => setSheet(null)} onAdd={add} />}
    </div>
  );
}
