import { api } from "./api";
import type { EstimatedFood, Food, PackagedFood, SaveFood, Unit } from "./types";

export const plain = (text: string) =>
  text
    .normalize("NFD")
    .replace(/\p{Diacritic}/gu, "")
    .toLowerCase()
    .trim();

// Anything of hers with a name, foods and recipes alike, by any part of it.
export function search<T extends { name: string }>(items: readonly T[], text: string): T[] {
  const wanted = plain(text);
  return wanted === "" ? [...items] : items.filter((item) => plain(item.name).includes(wanted));
}

// A food with no density is a fixed portion she counts; one with a density is weighed or measured.
export const countedByPortion = (food: Pick<Food, "carbsPer100g">): boolean => food.carbsPer100g === null;

type Identity = Pick<SaveFood, "barcode" | "name" | "carbsPer100g" | "unit">;

// The food she already has for this product: the same barcode, or with no barcode to go by, the
// same name with the same numbers.
export function existing(foods: readonly Food[], candidate: Identity): Food | undefined {
  if (candidate.barcode) {
    const sameCode = foods.find((food) => food.barcode === candidate.barcode);
    if (sameCode) {
      return sameCode;
    }
  }
  return foods.find(
    (food) =>
      plain(food.name) === plain(candidate.name) &&
      food.carbsPer100g === candidate.carbsPer100g &&
      food.unit === candidate.unit &&
      (!candidate.barcode || !food.barcode),
  );
}

// Saving from a label or a barcode must not pile up copies of the same product.
export async function keep(food: SaveFood): Promise<Food> {
  return existing(await api.foods(), food) ?? (await api.createFood(food));
}

// Where a food's numbers came from, the numbers it gave, and the barcode that names its product.
export interface Origin {
  source: Food["source"];
  barcode: string | null;
  carbsPer100g: number | null;
  portionCarbs: number | null;
}

export const originOf = (food: Food | null): Origin =>
  food
    ? { source: food.source, barcode: food.barcode, carbsPer100g: food.carbsPer100g, portionCarbs: food.portionCarbs }
    : { source: "manual", barcode: null, carbsPer100g: null, portionCarbs: null };

// A pack read for her pantry, as the food's fields start: what the pack does not say is left for her.
export function fromPack(
  pack: PackagedFood,
  source: "barcode" | "label",
  barcode: string | null,
): { name: string; unit: Unit; density: string; portion: string; origin: Origin } {
  return {
    name: pack.name ?? "",
    unit: pack.unit,
    density: String(pack.carbsPer100g),
    portion: pack.servingGrams === null ? "" : String(pack.servingGrams),
    origin: { source, barcode, carbsPer100g: pack.carbsPer100g, portionCarbs: null },
  };
}

// A food the model worked out, as the food's fields start: weighed, or counted by the piece.
export function fromEstimated(food: EstimatedFood): {
  name: string;
  byWeight: boolean;
  unit: Unit;
  density: string;
  portion: string;
  portionCarbs: string;
  origin: Origin;
} {
  const byWeight = food.carbsPer100g !== null;
  return {
    name: food.name,
    byWeight,
    unit: food.unit,
    density: byWeight ? String(food.carbsPer100g) : "",
    portion: byWeight && food.portionGrams !== null ? String(food.portionGrams) : "",
    portionCarbs: byWeight || food.portionCarbs === null ? "" : String(food.portionCarbs),
    origin: {
      source: "estimate",
      barcode: null,
      carbsPer100g: food.carbsPer100g,
      portionCarbs: byWeight ? null : food.portionCarbs,
    },
  };
}

// Numbers she typed or changed are hers; an untouched label, barcode or estimate keeps its origin.
export function sourceFor(
  origin: Origin,
  byWeight: boolean,
  per100: number | null,
  fixed: number | null = null,
): Food["source"] {
  const untouched = byWeight
    ? per100 !== null && per100 === origin.carbsPer100g
    : fixed !== null && origin.carbsPer100g === null && fixed === origin.portionCarbs;
  return untouched ? origin.source : "manual";
}
