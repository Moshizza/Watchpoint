import type { LocalizedName } from '@watchpoint/model';

/** Step kinds of a procedure (ALM §12), camel-cased as the API sends them. */
export type ProcedureStepKind = 'instruction' | 'checklist' | 'question' | 'input' | 'call' | 'action' | 'wait';

export interface ProcedureChoice {
  value: string;
  label: LocalizedName | string;
}

/** Parameters per kind (ALM §12); unknown members are ignored. */
export interface ProcedureStepParameters {
  /** Checklist: the items to tick. */
  items?: (LocalizedName | string)[];
  /** Question, input of type `choice`. */
  choices?: ProcedureChoice[];
  /** Input. */
  type?: 'text' | 'number' | 'choice' | 'photo';
  /** Call. */
  contactSource?: 'location' | 'fixed';
  phone?: string;
  intercomDevice?: string;
  /** Action: a device command or an automation. */
  command?: { path: string; device?: string; arguments?: Record<string, unknown> };
  automation?: string;
  /** What the automation is given. */
  parameters?: Record<string, unknown>;
  /** Wait: ISO 8601 duration. */
  duration?: string;
}

export interface ProcedureBranch {
  answer: string;
  gotoStepId: string;
}

export interface ProcedureStep {
  id: string;
  kind: ProcedureStepKind;
  label: LocalizedName | string;
  mandatory: boolean;
  parameters?: ProcedureStepParameters | null;
  branches?: ProcedureBranch[] | null;
}

/** The procedure definition snapshot attached to an alarm (ALM §12). */
export interface Procedure {
  id: string;
  name: LocalizedName | string;
  steps: ProcedureStep[];
  version: number;
}

/** A saved answer (`ProcedureAnswer`): the value as text, and whether it marks a false alarm. */
export interface ProcedureAnswer {
  value: string;
  falseAlarm?: boolean;
}

export type ProcedureAnswers = Record<string, ProcedureAnswer>;

/**
 * The steps the operator goes through, in order: a question whose answer matches a branch jumps to the branch's step,
 * so the steps in between are skipped (and are not mandatory, ALM §12). Unanswered questions do not jump.
 */
export function reachableSteps(procedure: Procedure, answers: ProcedureAnswers): ProcedureStep[] {
  const steps = procedure.steps;
  const out: ProcedureStep[] = [];
  const seen = new Set<string>();
  let index = 0;
  while (index < steps.length) {
    const step = steps[index];
    if (step === undefined || seen.has(step.id)) {
      break;
    }
    seen.add(step.id);
    out.push(step);
    const answer = answers[step.id]?.value;
    const branch = answer === undefined ? undefined : step.branches?.find((b) => b.answer === answer);
    const target = branch === undefined ? -1 : steps.findIndex((s) => s.id === branch.gotoStepId);
    index = target > index ? target : index + 1;
  }
  return out;
}

/** Mandatory reachable steps without an answer: closing is refused while any remain (UIO §8). */
export function missingMandatory(procedure: Procedure, answers: ProcedureAnswers): ProcedureStep[] {
  return reachableSteps(procedure, answers).filter((step) => step.mandatory && answers[step.id] === undefined);
}

/** Progress indicator: answered reachable steps over reachable steps. */
export function procedureProgress(procedure: Procedure, answers: ProcedureAnswers): { done: number; total: number } {
  const reachable = reachableSteps(procedure, answers);
  return { done: reachable.filter((step) => answers[step.id] !== undefined).length, total: reachable.length };
}
