import fs from "node:fs";
import path from "node:path";

export interface RecipeManifest {
  id: string;
  version: string;
  title: string;
  summary: string;
  effects: "read_only" | "edit_document" | "export_only";
  units: "m" | "mm" | "ft" | "in";
  minRevitYear?: number;
  keywords?: string[];
  transactionMode?: "auto" | "manual" | "read_only" | "none";
}

export interface LoadedRecipe {
  manifest: RecipeManifest;
  recipeCode: string;
  verifyCode?: string;
}

export class RecipeRegistry {
  private readonly recipes = new Map<string, LoadedRecipe>();

  constructor(private readonly recipesDir: string) {
    this.reload();
  }

  reload(): void {
    this.recipes.clear();
    if (!fs.existsSync(this.recipesDir)) return;

    for (const entry of fs.readdirSync(this.recipesDir, { withFileTypes: true })) {
      if (!entry.isDirectory()) continue;
      const dir = path.join(this.recipesDir, entry.name);
      const manifestPath = path.join(dir, "manifest.json");
      const recipePath = path.join(dir, "recipe.cs");
      if (!fs.existsSync(manifestPath) || !fs.existsSync(recipePath)) continue;

      try {
        const manifest = JSON.parse(fs.readFileSync(manifestPath, "utf8")) as RecipeManifest;
        const recipeCode = fs.readFileSync(recipePath, "utf8");
        const verifyPath = path.join(dir, "verify.cs");
        const verifyCode = fs.existsSync(verifyPath) ? fs.readFileSync(verifyPath, "utf8") : undefined;
        if (manifest.id) {
          this.recipes.set(manifest.id, { manifest, recipeCode, verifyCode });
        }
      } catch (err) {
        console.warn(`[recipes] Failed to load recipe in ${entry.name}:`, err);
      }
    }
  }

  get(id: string): LoadedRecipe | undefined {
    return this.recipes.get(id);
  }

  search(query?: string, effects?: string, limit = 10): RecipeManifest[] {
    const terms = (query ?? "")
      .toLowerCase()
      .split(/\s+/)
      .filter((t) => t.length >= 2);

    const scored: Array<{ manifest: RecipeManifest; score: number }> = [];
    for (const { manifest } of this.recipes.values()) {
      if (effects && manifest.effects !== effects) continue;
      if (terms.length === 0) {
        scored.push({ manifest, score: 1 });
        continue;
      }
      const hay = `${manifest.id} ${manifest.title} ${manifest.summary} ${(manifest.keywords ?? []).join(" ")}`.toLowerCase();
      let score = 0;
      for (const term of terms) {
        if (hay.includes(term)) score += 1;
      }
      if (score > 0) scored.push({ manifest, score });
    }

    return scored
      .sort((a, b) => b.score - a.score)
      .slice(0, limit)
      .map((x) => x.manifest);
  }
}
