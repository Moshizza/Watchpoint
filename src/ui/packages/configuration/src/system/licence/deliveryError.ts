/**
 * What the words a channel gives for a failed message mean (NOT §7.1), as a key of `config.licence.warnings.errors`. They are the names of errors,
 * codes of providers and words of the system, in English; anything else is `other`.
 */
const meanings: readonly (readonly [RegExp, string])[] = [
  [/^(timeout$|TimeoutException:|http 408$)/, 'timeout'],
  [/^(SslHandshakeException:|no connection: SecureConnectionError)/, 'secure'],
  [/^(no connection:|(Socket|IO|HttpRequest|ServiceNotConnected|SmtpProtocol)Exception:)/, 'connection'],
  [/^((ServiceNotAuthenticated|Authentication)Exception:|http 40[13]$)/, 'signIn'],
  [/^((signing )?secret unavailable:|security none is not allowed$|notifications\.channel\.invalid$)/, 'settings'],
  [/^message\.too_large$/, 'tooLarge'],
  [/^modem /, 'modem'],
  [/^((http|smtp) \d{3}|(twilio|vonage)( |$)|not accepted by the provider$|unreadable answer$)/, 'refused'],
];

export const deliveryErrorOf = (words: string): string => meanings.find(([form]) => form.test(words))?.[1] ?? 'other';
