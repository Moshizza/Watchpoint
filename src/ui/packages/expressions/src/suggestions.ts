/** Optimal string alignment distance, as the C# `Suggestions.DamerauLevenshteinDistance`. */
export function damerauLevenshtein(source: string, target: string): number {
  if (source.length === 0) {
    return target.length;
  }
  if (target.length === 0) {
    return source.length;
  }
  const rows = source.length + 1;
  const cols = target.length + 1;
  const m = new Int32Array(rows * cols);
  for (let i = 0; i < rows; i++) {
    m[i * cols] = i;
  }
  for (let j = 0; j < cols; j++) {
    m[j] = j;
  }
  const at = (i: number, j: number): number => m[i * cols + j] ?? 0;
  for (let i = 1; i < rows; i++) {
    for (let j = 1; j < cols; j++) {
      const cost = source[i - 1] === target[j - 1] ? 0 : 1;
      let value = Math.min(at(i - 1, j) + 1, at(i, j - 1) + 1, at(i - 1, j - 1) + cost);
      if (i > 1 && j > 1 && source[i - 1] === target[j - 2] && source[i - 2] === target[j - 1]) {
        value = Math.min(value, at(i - 2, j - 2) + cost);
      }
      m[i * cols + j] = value;
    }
  }
  return at(rows - 1, cols - 1);
}

/** Candidates within distance 2, nearest first (stable), without duplicates. */
export function findSuggestions(input: string, candidates: Iterable<string>): string[] {
  const found: { candidate: string; distance: number }[] = [];
  for (const candidate of candidates) {
    const distance = damerauLevenshtein(input, candidate);
    if (distance <= 2) {
      found.push({ candidate, distance });
    }
  }
  found.sort((a, b) => a.distance - b.distance);
  return [...new Set(found.map((f) => f.candidate))];
}
