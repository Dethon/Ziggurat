import { useId, useState } from "react";
import { api } from "../api";
import { formatGrams, fromFood, parseAmount } from "../carbs";
import { useConfirm } from "../components/Confirm";
import { Icon, type IconName } from "../components/Icon";
import { Jar } from "../components/Illustrations";
import { ProductFinder, type Found } from "../components/ProductFinder";
import { ShareChips } from "../components/ShareChips";
import { Sheet } from "../components/Sheet";
import { SheetError } from "../components/SheetError";
import { useEdit } from "../editing";
import { errorMessage } from "../errors";
import { countedByPortion, fromEstimated, fromPack, search, type Origin } from "../foods";
import { bindUnits } from "../meal";
import { usePantry } from "../pantry";
import { asFood, describeRecipe, helping, shelf, usedIn, type ShelfEntry } from "../recipes";
import { blankFood, foodRecord, type FoodFields } from "../records";
import { useSettings } from "../settings";
import type { DraftItem, Food, Recipe } from "../types";
import { FoodEstimateSheet } from "./FoodEstimateSheet";

type View =
  | { kind: "list" }
  | { kind: "amount"; food: Food }
  | { kind: "helping"; recipe: Recipe }
  | { kind: "edit"; food: Food | null; already?: boolean };

const SOURCE_ICON: Record<Food["source"], IconName> = { barcode: "barcode", label: "label", manual: "pencil", estimate: "sparkle" };

// Her own foods and recipes, opened from a meal to add one to it. Changing them lives on the Foods tab.
// `labels` says whether a new food can be read off a photo of its nutrition table, and `estimates`
// whether the model can work one out from her words or pictures, as on the meal screen.
export function FoodsSheet({
  labels,
  estimates,
  onClose,
  onAdd,
}: {
  labels: boolean;
  estimates: boolean;
  onClose: () => void;
  onAdd: (item: DraftItem) => void;
}) {
  const { t } = useSettings();
  const { foods, recipes, error, reload } = usePantry(t);
  const [view, setView] = useState<View>({ kind: "list" });

  const backToList = () => {
    setView({ kind: "list" });
    void reload();
  };

  if (view.kind === "amount") {
    return <AmountSheet food={view.food} onAdd={onAdd} onClose={onClose} onBack={backToList} />;
  }

  if (view.kind === "helping") {
    return <HelpingSheet recipe={view.recipe} foods={foods ?? []} onAdd={onAdd} onClose={onClose} onBack={backToList} />;
  }

  if (view.kind === "edit") {
    return (
      <FoodSheet
        key={view.food?.id ?? "new"}
        food={view.food}
        already={view.already}
        labels={labels}
        estimates={estimates}
        usedBy={view.food ? usedIn(recipes ?? [], view.food.id).map((recipe) => recipe.name) : []}
        onOpen={(food) => setView({ kind: "edit", food, already: true })}
        onDone={backToList}
        onElsewhere={() => void reload()}
        onClose={onClose}
        onBack={backToList}
      />
    );
  }

  return (
    <Sheet title={t("myFoods")} onClose={onClose}>
      <FoodList
        foods={foods}
        recipes={recipes}
        error={error}
        onPick={(entry) =>
          setView(entry.kind === "food" ? { kind: "amount", food: entry.food } : { kind: "helping", recipe: entry.recipe })
        }
        onNew={() => setView({ kind: "edit", food: null })}
      />
    </Sheet>
  );
}

export function describe(food: Food, t: ReturnType<typeof useSettings>["t"], language: string): string {
  if (countedByPortion(food)) {
    return t("foodPerPortion", { n: formatGrams(food.portionCarbs ?? 0) });
  }
  const density = t("per100", { n: food.carbsPer100g!.toLocaleString(language), unit: food.unit });
  return food.portionGrams === null
    ? density
    : `${density} · ${t("foodUsual", { n: formatGrams(food.portionGrams), unit: food.unit })}`;
}

// One row of the list, decided once: what it shows and what it is.
function rowOf(entry: ShelfEntry, foods: readonly Food[], t: ReturnType<typeof useSettings>["t"], language: string) {
  return entry.kind === "food"
    ? { key: `food-${entry.food.id}`, icon: SOURCE_ICON[entry.food.source], meta: describe(entry.food, t, language) }
    : { key: `recipe-${entry.recipe.id}`, icon: "pot" as const, meta: describeRecipe(entry.recipe, foods, t, language) };
}

export function FoodList({
  foods,
  recipes,
  error,
  onPick,
  onAdd,
  onNew,
  framed = false,
}: {
  foods: Food[] | null;
  // Her recipes, listed among her foods; left out where only a food will do.
  recipes?: Recipe[] | null;
  error: string | null;
  onPick: (entry: ShelfEntry) => void;
  // A separate "+" on each row, where tapping the row itself does something else.
  onAdd?: (entry: ShelfEntry) => void;
  // Without it the list offers no button of its own (the screen pins one instead).
  onNew?: () => void;
  // On a screen the list sits on a card; in a sheet it sits on the sheet.
  framed?: boolean;
}) {
  const { t, language } = useSettings();
  const [query, setQuery] = useState("");
  const loaded = foods !== null && recipes !== null;
  const entries = loaded ? shelf(foods, recipes ?? []) : [];
  const shown = search(entries, query);

  return (
    <div className="sheet-form">
      {error && (
        <p className="notice notice-error" role="alert">
          <Icon name="alert" size={18} /> <span>{error}</span>
        </p>
      )}
      {loaded && entries.length === 0 && (
        <div className="empty compact">
          <Jar />
          <p className="empty-title">{t("foodsEmpty")}</p>
          <p className="small">{t("foodsEmptyHint")}</p>
        </div>
      )}
      {loaded && entries.length > 0 && (
        <>
          <label className="search">
            <Icon name="search" size={20} />
            <input
              type="search"
              value={query}
              placeholder={t("foodSearch")}
              aria-label={t("foodSearch")}
              onChange={(event) => setQuery(event.target.value)}
            />
          </label>
          {shown.length === 0 && <p className="muted">{t("foodNone")}</p>}
          <ul className={framed ? "foods card foods-card" : "foods"}>
            {shown.map((entry) => {
              const row = rowOf(entry, foods ?? [], t, language);
              return (
                <li key={row.key} className="food-item">
                  <button type="button" className="food-row" onClick={() => onPick(entry)}>
                    <span className="food-source" aria-hidden="true">
                      <Icon name={row.icon} size={20} />
                    </span>
                    <span className="item-text">
                      <span className="item-name">{entry.name}</span>
                      <span className="item-meta">{row.meta}</span>
                    </span>
                    {!onAdd && <Icon name="chevronRight" size={20} />}
                  </button>
                  {onAdd && (
                    <button
                      type="button"
                      className="food-add"
                      aria-label={t("addFoodToMeal", { name: entry.name })}
                      onClick={() => onAdd(entry)}
                    >
                      <Icon name="plus" size={22} />
                    </button>
                  )}
                </li>
              );
            })}
          </ul>
        </>
      )}
      {onNew && (
        <button type="button" className="button button-secondary" onClick={onNew}>
          <Icon name="plus" />
          {t("foodNew")}
        </button>
      )}
    </div>
  );
}

// How much of one of her foods, with her usual amount already in.
export function AmountSheet({
  food,
  onAdd,
  onClose,
  onBack,
  toItem = (amount) => fromFood(food, amount),
  servings = false,
}: {
  food: Food;
  onAdd: (item: DraftItem) => void;
  onClose: () => void;
  onBack?: () => void;
  // What the amount becomes in the meal; a helping of a recipe remembers the recipe instead.
  toItem?: (amount: number) => DraftItem;
  // A count of a recipe's servings rather than of a food's portions.
  servings?: boolean;
}) {
  const { t, language } = useSettings();
  const formId = useId();
  const byWeight = food.carbsPer100g !== null;
  // A weighed food starts at her usual amount; a fixed portion starts at one of them.
  const usual = byWeight ? food.portionGrams : 1;
  const [amount, setAmount] = useState(usual === null ? "" : String(usual));
  const eaten = parseAmount(amount);
  const carbs = eaten === null ? null : toItem(eaten).carbs;
  const valid = eaten !== null && eaten > 0;
  const howMany = servings ? "recipeHowMany" : "foodHowMany";

  return (
    <Sheet
      title={food.name}
      onClose={onClose}
      onBack={onBack}
      footer={
        <button type="submit" form={formId} className="button button-primary button-big" disabled={!valid}>
          {t("addToMeal")}
        </button>
      }
    >
      <form
        id={formId}
        className="sheet-form"
        onSubmit={(event) => {
          event.preventDefault();
          if (valid) {
            onAdd(toItem(eaten));
          }
        }}
      >
        <p className="per100">{describe(food, t, language)}</p>
        <label className="field">
          <span className="field-label">
            {t(!byWeight ? howMany : food.unit === "ml" ? "amountDrunk" : "amountEaten")}
          </span>
          <span className="amount-input">
            <input inputMode="decimal" value={amount} onChange={(event) => setAmount(event.target.value)} />
            {byWeight && <span className="amount-unit">{food.unit}</span>}
          </span>
        </label>
        {usual !== null && (
          <ShareChips
            base={usual}
            unit={byWeight ? food.unit : undefined}
            current={eaten}
            label={t(byWeight ? "amountEaten" : howMany)}
            onPick={(value) => setAmount(String(value))}
          />
        )}
        <p className="packaged-result" aria-live="polite">
          {carbs !== null ? t("carbsFromAmount", { carbs: formatGrams(carbs) }) : " "}
        </p>
      </form>
    </Sheet>
  );
}

// How much of one of her recipes: grams of the pot, or how many of its servings. A recipe missing an
// ingredient has no carbs to count, so it says so instead.
export function HelpingSheet({
  recipe,
  foods,
  onAdd,
  onClose,
  onBack,
}: {
  recipe: Recipe;
  foods: readonly Food[];
  onAdd: (item: DraftItem) => void;
  onClose: () => void;
  onBack?: () => void;
}) {
  const { t } = useSettings();
  const food = asFood(recipe, foods);
  if (food === null) {
    return (
      <Sheet title={recipe.name} onClose={onClose} onBack={onBack}>
        <p className="notice notice-error" role="alert">
          <Icon name="alert" size={18} /> <span>{t("recipeIncomplete")}</span>
        </p>
      </Sheet>
    );
  }
  return (
    <AmountSheet
      food={food}
      servings={recipe.servings !== null}
      toItem={(amount) => helping(recipe, foods, amount)!}
      onAdd={onAdd}
      onClose={onClose}
      onBack={onBack}
    />
  );
}

// A new food or one of hers, to change or delete. A new one can be filled in from a pack, by its
// barcode or a photo of its nutrition table, or by the model from her words, photos or a video; a pack
// she already keeps opens that food instead (`onOpen`), which then says so (`already`).
export function FoodSheet({
  food,
  already = false,
  labels,
  estimates,
  usedBy = [],
  onOpen,
  onDone,
  onElsewhere,
  onClose,
  onBack,
}: {
  food: Food | null;
  already?: boolean;
  labels: boolean;
  estimates: boolean;
  // The names of the recipes that use this food, which keep it from being deleted.
  usedBy?: readonly string[];
  onOpen: (food: Food) => void;
  // With the food as saved, or nothing once it is deleted.
  onDone: (saved: Food | null) => void;
  // One of hers was found changed, or deleted, from another phone.
  onElsewhere: () => void;
  onClose: () => void;
  onBack?: () => void;
}) {
  const { t } = useSettings();
  const formId = useId();
  const [confirm, confirming] = useConfirm();
  const edit = useEdit(foodRecord, food ? { record: food } : { blank: blankFood, create: api.createFood });
  const { name, byWeight, unit, density, portion, portionCarbs, origin } = edit.fields;
  // Which way of filling a new food in is open: a pack, or the model.
  const [filling, setFilling] = useState<"pack" | "estimate" | null>(null);
  // What the label reading or the model had to say about the numbers, beside them.
  const [packNote, setPackNote] = useState<string | null>(null);

  const per100 = parseAmount(density);
  const usual = parseAmount(portion);
  const fixed = parseAmount(portionCarbs);
  const valid =
    name.trim() !== "" &&
    (byWeight ? per100 !== null && per100 <= 100 && (portion.trim() === "" || (usual !== null && usual > 0)) : fixed !== null);

  function fill(fields: Partial<FoodFields>, note: string | null) {
    edit.set(fields);
    setPackNote(note);
    setFilling(null);
  }

  // The pack as a food she keeps already, which opens instead, or its numbers.
  const fromFound = ({ food: pack, source, barcode }: Found) =>
    edit.run(
      async () => (pack.foodId ? (await api.foods()).find((f) => f.id === pack.foodId) : undefined),
      (kept) => (kept ? onOpen(kept) : fill({ byWeight: true, ...fromPack(pack, source, barcode ?? null) }, pack.note)),
      (failure) => {
        setFilling(null);
        return errorMessage(failure, t);
      },
    );

  if (filling === "pack") {
    return (
      <Sheet title={t("foodFromPack")} onClose={onClose} onBack={() => setFilling(null)}>
        <ProductFinder labels={labels} onFound={(found) => void fromFound(found)} />
      </Sheet>
    );
  }

  if (filling === "estimate") {
    return <FoodEstimateSheet onEstimated={(estimated) => fill(fromEstimated(estimated), estimated.note)} onClose={onClose} onBack={() => setFilling(null)} />;
  }

  return (
    <Sheet
      title={t(food ? "foodEdit" : "foodNew")}
      onClose={onClose}
      onBack={onBack}
      footer={
        <button type="submit" form={formId} className="button button-primary button-big" disabled={!edit.canSave || !valid}>
          {t("foodSave")}
        </button>
      }
    >
      <form
        id={formId}
        className="sheet-form"
        onSubmit={(event) => {
          event.preventDefault();
          if (valid) {
            void edit.save({ saved: onDone, elsewhere: onElsewhere });
          }
        }}
      >
        {already && (
          <p className="notice">
            <Icon name="jar" size={18} /> <span>{t("foodAlready")}</span>
          </p>
        )}
        {food === null && (
          <>
            <button type="button" className="button button-secondary" onClick={() => setFilling("pack")}>
              <Icon name="barcode" />
              {t(origin.source === "barcode" || origin.source === "label" ? "foodFromPackAgain" : "foodFromPack")}
            </button>
            {estimates && (
              <button type="button" className="button button-secondary" onClick={() => setFilling("estimate")}>
                <Icon name="sparkle" />
                {t(origin.source === "estimate" ? "foodByAiAgain" : "foodByAi")}
              </button>
            )}
          </>
        )}
        {origin.source !== "manual" && food === null && <Provenance origin={origin} />}
        {packNote && (
          <p className="notice">
            <Icon name="info" size={18} /> <span>{bindUnits(packNote)}</span>
          </p>
        )}
        <label className="field">
          <span className="field-label">{t("name")}</span>
          <input value={name} autoFocus={food === null} onChange={(event) => edit.set({ name: event.target.value })} />
        </label>

        <div className="field">
          <span className="field-label" id={`${formId}-kind`}>
            {t("foodKind")}
          </span>
          <div className="segmented" role="group" aria-labelledby={`${formId}-kind`}>
            {[true, false].map((weight) => (
              <button
                key={String(weight)}
                type="button"
                className={byWeight === weight ? "segment segment-on" : "segment"}
                aria-pressed={byWeight === weight}
                onClick={() => edit.set({ byWeight: weight })}
              >
                {t(weight ? "foodByWeight" : "foodByPortion")}
              </button>
            ))}
          </div>
          <p className="muted small">{t(byWeight ? "foodByWeightHint" : "foodByPortionHint")}</p>
        </div>

        {byWeight ? (
          <>
            <div className="field">
              <span className="field-label" id={`${formId}-unit`}>
                {t("foodUnit")}
              </span>
              <div className="segmented" role="group" aria-labelledby={`${formId}-unit`}>
                {(["g", "ml"] as const).map((option) => (
                  <button
                    key={option}
                    type="button"
                    className={unit === option ? "segment segment-on" : "segment"}
                    aria-pressed={unit === option}
                    onClick={() => edit.set({ unit: option })}
                  >
                    {option}
                  </button>
                ))}
              </div>
            </div>
            <label className="field">
              <span className="field-label">{t("foodCarbsPer100", { unit })}</span>
              <input inputMode="decimal" value={density} onChange={(event) => edit.set({ density: event.target.value })} />
            </label>
            <label className="field">
              <span className="field-label">{t("foodUsualAmount", { unit })}</span>
              <input inputMode="decimal" value={portion} onChange={(event) => edit.set({ portion: event.target.value })} />
            </label>
          </>
        ) : (
          <label className="field">
            <span className="field-label">{t("foodPortionCarbs")}</span>
            <input inputMode="decimal" value={portionCarbs} onChange={(event) => edit.set({ portionCarbs: event.target.value })} />
          </label>
        )}

        <SheetError text={edit.error} />
        {food && usedBy.length > 0 && (
          <p className="muted small provenance-line">
            <Icon name="pot" size={18} />
            <span>{t("foodInRecipes", { names: usedBy.join(", ") })}</span>
          </p>
        )}
        {food && (
          <button
            type="button"
            className="button button-quiet danger"
            disabled={edit.busy || edit.gone || usedBy.length > 0}
            onClick={async () => {
              if (await confirm({ title: t("foodDeleteTitle"), body: t("foodDeleteBody"), confirm: t("foodDelete") })) {
                void edit.run(
                  () => api.deleteFood(food.id),
                  () => onDone(null),
                  (failure) => errorMessage(failure, t, "deleteFood"),
                );
              }
            }}
          >
            <Icon name="trash" size={20} />
            {t("foodDelete")}
          </button>
        )}
      </form>
      {confirming}
    </Sheet>
  );
}

// Where a new food's numbers came from, before she saves it: a product looked up, a label read, or
// the model's estimate, which she is asked to check.
function Provenance({ origin }: { origin: Origin }) {
  const { t } = useSettings();
  return (
    <p className="muted small provenance-line">
      <Icon name={SOURCE_ICON[origin.source]} size={18} />
      <span>
        {origin.source === "barcode"
          ? t("sourceProduct", { code: origin.barcode ?? "" })
          : origin.source === "estimate"
            ? t("sourceEstimateFood")
            : t("sourceLabel")}
      </span>
    </p>
  );
}
