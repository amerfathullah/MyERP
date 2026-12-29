/**
 * Eight characters that tell one id from another, for labels of records without a number.
 * Ids are sequential, so their first characters are a timestamp that records created close together
 * share. These come from the middle, which is random. Matches GuidExtensions.ToShortCode on the server.
 */
export function shortId(id: string | null | undefined): string {
  return (id ?? '').replace(/-/g, '').substring(12, 20).toUpperCase();
}
