import { Icon } from "../../components/Icon";
import { usuals } from "../../meal";
import { useSettings } from "../../settings";
import type { Food } from "../../types";

export type WaySheet = "foods" | "packaged" | "manual";

// The foods of hers she uses most, a tap each.
export function Usuals({ foods, onPick }: { foods: Food[]; onPick: (food: Food) => void }) {
  const { t } = useSettings();
  const most = usuals(foods);
  return (
    most.length > 0 && (
      <section className="usuals" aria-labelledby="usuals-title">
        <h2 id="usuals-title">{t("usualsTitle")}</h2>
        {/* A few fit as they are; more run in one row that scrolls sideways. */}
        <div className={most.length > 4 ? "chips chips-scroll" : "chips"}>
          {most.map((food) => (
            <button key={food.id} type="button" className="chip chip-food" onClick={() => onPick(food)}>
              <Icon name="plus" size={18} />
              {food.name}
            </button>
          ))}
        </div>
      </section>
    )
  );
}

// Every way in that asks the model nothing about the plate: her pantry, a pack, her own number.
export function OtherWays({
  started,
  labels,
  onOpen,
}: {
  started: boolean;
  labels: boolean;
  onOpen: (sheet: WaySheet) => void;
}) {
  const { t } = useSettings();
  return (
    <section className="add-more" aria-labelledby="add-title">
      {/* "No photo?" only while there is none: once a photo or a clip is in, the rest is added to it. */}
      <h2 id="add-title">{t(started ? "addMore" : "otherWaysTitle")}</h2>
      <div className="tiles">
        <button type="button" className="tile" onClick={() => onOpen("foods")}>
          <Icon name="jar" size={26} />
          {t("myFoods")}
        </button>
        <button type="button" className="tile" onClick={() => onOpen("packaged")}>
          <Icon name="barcode" size={26} />
          {t(labels ? "packaged" : "packagedHintBarcode")}
        </button>
        <button type="button" className="tile" onClick={() => onOpen("manual")}>
          <Icon name="pencil" size={26} />
          {t("manual")}
        </button>
      </div>
    </section>
  );
}
