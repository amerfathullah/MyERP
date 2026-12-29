/**
 * Extracts the most specific human-readable message from an ABP HTTP error payload.
 * BusinessException.WithData("detail", ...) and .WithData("reason", ...) populate
 * `err.error.error.data`, which is more actionable than the generic localized `message`.
 * Rejected input lists the reason per field in `validationErrors`.
 */
export function extractAbpErrorOrNull(err: any): string | null {
  const abpError = err?.error?.error;
  const candidates = [
    abpError?.data?.detail,
    abpError?.data?.reason,
    validationMessages(abpError),
    abpError?.message,
    err?.error?.message,
  ];

  for (const candidate of candidates) {
    if (typeof candidate === 'string' && candidate.trim().length > 0) {
      return candidate;
    }
  }

  return null;
}

function validationMessages(abpError: any): string | null {
  const errors = abpError?.validationErrors;
  return Array.isArray(errors) ? errors.map((e) => e?.message).filter(Boolean).join(' ') : null;
}

export function extractAbpErrorMessage(err: any, fallback: string): string {
  return extractAbpErrorOrNull(err) ?? fallback;
}
