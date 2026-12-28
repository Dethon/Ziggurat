import { useCallback, useEffect, useState } from "react";
import { api } from "./api";
import { useReturn } from "./clock";
import { errorMessage } from "./errors";
import type { Translate } from "./i18n";
import { openReads } from "./reads";
import type { Food, Recipe } from "./types";

// Her pantry as a screen or sheet shows it: her foods and her recipes, fetched together because a
// recipe's carbs are counted from the foods, and fetched again after anything changes.
export function usePantry(t: Translate) {
  const [foods, setFoods] = useState<Food[] | null>(null);
  const [recipes, setRecipes] = useState<Recipe[] | null>(null);
  const [error, setError] = useState<string | null>(null);

  const [reads] = useState(openReads);

  const reload = useCallback(
    () =>
      reads.read(
        () => Promise.all([api.foods(), api.recipes()]),
        ([foodList, recipeList]) => {
          setFoods(foodList);
          setRecipes(recipeList);
          setError(null);
        },
        (failure) => setError(errorMessage(failure, t)),
      ),
    [t, reads],
  );

  useEffect(() => {
    void reload();
  }, [reload]);
  useReturn(reload);

  return { foods, recipes, error, reload };
}
