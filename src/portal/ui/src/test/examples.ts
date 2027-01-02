import type { Schema } from '../api.ts';

export const site: Schema['InstallationView'] = {
  id: 'inst-1',
  name: 'Head office',
  country: 'MA',
  customerId: 'org-1',
  customerName: 'Bank',
  firstSeenAt: '2026-01-10T08:00:00Z',
  lastCheckInAt: '2026-12-20T08:00:00Z',
  duplicate: false,
  openFlags: null,
  pushCode: false,
  licence: {
    licenceId: 'LIC-2026-1',
    version: 2,
    revoked: false,
    edition: 'professional',
    model: 'subscription',
    until: '2099-06-30',
    quotas: { deviceUnits: 1600, desktopSeats: 8, webSeats: null, mobileUsers: 10, nodes: 2, remoteHosts: 5 },
  },
};

export const requestRow: Schema['RequestRow'] = {
  id: 'r-1',
  kind: 'renewal',
  status: 'submitted',
  receivedAt: '2026-12-24T09:30:00Z',
  installationId: 'inst-1',
  siteName: 'Head office',
  customerId: 'org-1',
  customerName: 'Bank',
  work: null,
};

export const request: Schema['RequestView'] = {
  request: requestRow,
  revision: 0,
  uploaded: true,
  byTeam: false,
  hasCode: false,
  currentLicenceId: 'LIC-2026-1',
  site: { name: 'Head office', installationId: 'inst-1', timezone: 'Africa/Casablanca', country: 'MA' },
  nodes: ['node-1', 'node-2'],
  usage: { deviceUnits: 12.5, desktopSeats: 2, webSeats: 1, mobileUsers: 0, nodes: 2, remoteHosts: 0, features: [] },
  watchpointVersion: '1.4.0',
  createdAt: '2026-12-24T09:00:00Z',
  text: 'Please hurry',
  message: null,
  comments: [],
  team: null,
};

export const order: Schema['OrderView'] = {
  id: 'o-1',
  number: 'SO-17',
  customerId: 'org-1',
  customerName: 'Bank',
  partnerId: 'org-9',
  partnerName: 'Integrator',
  model: 'perpetual',
  until: '2030-01-31',
  createdAt: '2026-12-01T10:00:00Z',
  cancelled: false,
  countries: ['MA'],
  sites: [
    {
      number: 1,
      codeEnding: 'X7K2P',
      used: true,
      items: [
        { line: 1, productCode: 'WP-PRO', kind: 'edition', value: 'professional', quantity: 1 },
        { line: 2, productCode: 'WP-DU', kind: 'deviceUnits', value: null, quantity: 1200 },
        { line: 3, productCode: 'WP-SALTO', kind: 'feature', value: 'int.salto', quantity: 1 },
      ],
    },
    { number: 2, codeEnding: 'Q3M8A', used: false, items: [] },
  ],
};

const line = { orderNumber: 'SO-17', site: 1, taken: true, chosen: false };
/** The same request as the team sees it, taken by Nadia. */
export const reviewed: Schema['RequestView'] = {
  ...request,
  revision: 1,
  request: {
    ...requestRow,
    status: 'inReview',
    work: { assignedTo: 'Nadia', firstApproval: false, dueAt: '2099-01-01T00:00:00Z' },
  },
  team: {
    assignedTo: 'Nadia',
    firstApprovedBy: null,
    decidedBy: null,
    checks: [],
    lines: [
      {
        ...line,
        id: 'l-1',
        item: { line: 1, productCode: 'WP-PRO', kind: 'edition', value: 'professional', quantity: 1 },
      },
      {
        ...line,
        id: 'l-2',
        orderNumber: 'SO-18',
        taken: false,
        item: { line: 1, productCode: 'WP-DU', kind: 'deviceUnits', value: null, quantity: 100 },
      },
    ],
    content: null,
    type: null,
    licence: null,
  },
};

export const draft: Schema['DraftView'] = {
  licenceId: 'LIC-2026-1',
  version: 3,
  type: 'hardwareBound',
  model: { kind: 'perpetual', supportUntil: '2030-01-31', termEnd: null, expiresAt: null },
  edition: 'professional',
  quotas: { deviceUnits: 10, desktopSeats: 8, webSeats: null, mobileUsers: 10, nodes: 2, remoteHosts: 5 },
  features: [],
  countries: null,
  currentLicenceId: 'LIC-2026-1',
  currentVersion: 2,
  replaces: [],
  differences: [
    { what: 'model', from: 'subscription', to: 'perpetual' },
    { what: 'hardware', from: 'node-1', to: '4/5' },
    { what: 'feature', from: null, to: 'int.salto' },
  ],
};
