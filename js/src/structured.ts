/**
 * Parses an agent answer as JSON: the whole text, a fenced ```json block, or
 * the outermost JSON object or array in the text.
 */
export function parseJsonAnswer(text: string): unknown {
  const trimmed = text.trim();
  try {
    return JSON.parse(trimmed);
  } catch {
    // fall through to the lenient forms
  }

  const fenced = /```(?:json)?\s*([\s\S]*?)```/.exec(trimmed);
  if (fenced) {
    return JSON.parse(fenced[1].trim());
  }

  const starts = [trimmed.indexOf("{"), trimmed.indexOf("[")].filter((index) => index >= 0);
  if (starts.length > 0) {
    const start = Math.min(...starts);
    const end = Math.max(trimmed.lastIndexOf("}"), trimmed.lastIndexOf("]"));
    if (end > start) {
      return JSON.parse(trimmed.slice(start, end + 1));
    }
  }

  return JSON.parse(trimmed);
}
