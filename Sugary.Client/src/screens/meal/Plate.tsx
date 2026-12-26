import { Icon } from "../../components/Icon";
import { ItemRow } from "../../components/ItemRow";
import { bindUnits, grouped } from "../../meal";
import { useSettings } from "../../settings";
import type { DraftItem } from "../../types";

// What is on the plate: the foods the model estimated, with what it said of them, apart from the ones
// she counted herself.
export function Plate({ items, notes, onOpen }: { items: DraftItem[]; notes: string[]; onOpen: (id: string) => void }) {
  const { t } = useSettings();
  const { estimated, counted } = grouped(items);
  return (
    <>
      {estimated.length > 0 && (
        <section className="card item-group" aria-labelledby="estimated-title">
          <h2 id="estimated-title">{t("itemsTitle")}</h2>
          <Items items={estimated} onOpen={onOpen} />
          {notes.map((note) => (
            <p key={note} className="notice">
              <Icon name="info" size={18} /> <span>{bindUnits(note)}</span>
            </p>
          ))}
        </section>
      )}

      {counted.length > 0 && (
        <section className="card item-group counted" aria-labelledby="counted-title">
          <div>
            <h2 id="counted-title">{t("countedTitle")}</h2>
            <p className="muted small">{t("countedHint")}</p>
          </div>
          <Items items={counted} onOpen={onOpen} />
        </section>
      )}
    </>
  );
}

function Items({ items, onOpen }: { items: DraftItem[]; onOpen: (id: string) => void }) {
  return (
    <ul className="items">
      {items.map((item) => (
        <ItemRow key={item.id} item={item} onOpen={() => onOpen(item.id)} />
      ))}
    </ul>
  );
}
