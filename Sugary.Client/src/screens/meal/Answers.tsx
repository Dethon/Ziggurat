import type { RefObject } from "react";
import { Icon } from "../../components/Icon";
import { bindUnits } from "../../meal";
import { useSettings } from "../../settings";
import type { Question } from "../../types";

// The options of a question, the picked one tinted.
function Options({ options, picked, onPick }: { options: string[]; picked?: string; onPick: (option: string) => void }) {
  return options.map((option) => (
    <button
      key={option}
      type="button"
      className={picked === option ? "chip chip-on" : "chip"}
      aria-pressed={picked === option}
      onClick={() => onPick(option)}
    >
      {bindUnits(option)}
    </button>
  ));
}

// What the model still asks about the plate.
export function OpenQuestions({
  questions,
  answers,
  card,
  onAnswer,
}: {
  questions: Question[];
  answers: Record<string, string>;
  card: RefObject<HTMLElement | null>;
  onAnswer: (question: string, answer: string) => void;
}) {
  const { t } = useSettings();
  return (
    <section ref={card} className="card questions" aria-labelledby="questions-title">
      <div>
        <h2 id="questions-title">{t("questionsTitle")}</h2>
        <p className="muted small">{t("questionsHint")}</p>
      </div>
      {questions.map((question) => (
        <fieldset key={question.text} className="question">
          <legend>{bindUnits(question.text)}</legend>
          <div className="chips">
            <Options
              options={question.options}
              picked={answers[question.text]}
              onPick={(option) => onAnswer(question.text, option)}
            />
          </div>
        </fieldset>
      ))}
    </section>
  );
}

// The answers already in an estimate, each of which can be changed while its question is known
// (`asked`) and the model can still be asked again.
export function SentAnswers({
  answers,
  asked,
  fixed,
  changing,
  onChanging,
  onAnswer,
}: {
  answers: [question: string, answer: string][];
  asked: Record<string, Question>;
  fixed: boolean;
  changing: string | null;
  onChanging: (question: string | null) => void;
  onAnswer: (question: string, answer: string) => void;
}) {
  const { t } = useSettings();
  return (
    <section className="card answers" aria-labelledby="answers-title">
      <h2 id="answers-title">{t("answersTitle")}</h2>
      <ul className="answer-list">
        {answers.map(([text, answer]) => {
          const question = asked[text];
          const canChange = question !== undefined && !fixed;
          return (
            <li key={text} className="answer">
              <div className="answer-row">
                <span className="item-text">
                  <span className="item-meta">{bindUnits(text)}</span>
                  <span className="answer-given">{bindUnits(answer)}</span>
                </span>
                {canChange && changing !== text && (
                  <button
                    type="button"
                    className="button button-quiet button-small"
                    aria-label={t("changeAnswerSpoken", { question: text })}
                    onClick={() => onChanging(text)}
                  >
                    {t("changeAnswer")}
                  </button>
                )}
              </div>
              {canChange && changing === text && (
                <div className="chips" role="group" aria-label={text}>
                  <Options
                    options={question.options}
                    picked={answer}
                    onPick={(option) => {
                      if (option !== answer) {
                        onAnswer(text, option);
                      }
                      onChanging(null);
                    }}
                  />
                </div>
              )}
            </li>
          );
        })}
      </ul>
    </section>
  );
}

// What the model got wrong, in her words: a row until she opens it.
export function Correction({
  open,
  text,
  onOpen,
  onChange,
}: {
  open: boolean;
  text: string;
  onOpen: () => void;
  onChange: (text: string) => void;
}) {
  const { t } = useSettings();
  return (
    <section className="correction">
      {open || text ? (
        <label className="field">
          <span className="field-label">{t("correctionToggle")}</span>
          <textarea
            rows={2}
            autoFocus={open && !text}
            value={text}
            placeholder={t("correctionPlaceholder")}
            onChange={(event) => onChange(event.target.value)}
          />
        </label>
      ) : (
        <button type="button" className="row-button" onClick={onOpen}>
          <Icon name="pencil" size={20} />
          <span>{t("correctionToggle")}</span>
          <Icon name="chevron" size={20} />
        </button>
      )}
    </section>
  );
}
