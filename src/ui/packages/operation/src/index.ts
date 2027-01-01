/** Name of this package (workspace smoke test UIC-U-003). */
export const packageName = '@watchpoint/operation';

export * from './app/OperationApp.tsx';
export * from './app/context.tsx';
export * from './app/extensions.ts';
export * from './app/routes.tsx';
export { rememberedColours, rememberedSkin } from './app/SiteLook.tsx';
export { Connecting, connectingAfterMs } from './auth/Connecting.tsx';
export * from './alarms/extension.tsx';
export { ProcedureRunner, type ProcedureRunnerProps } from './alarms/ProcedureRunner.tsx';
export type { Procedure, ProcedureAnswers, ProcedureStep } from './alarms/procedure.ts';
export { CommandForm, parameterDefaults } from './commands/CommandForm.tsx';
export type { AvailableCommand } from './commands/model.ts';
export { useOperationText } from './commands/text.ts';
export { StepUpDialog, type StepUpDialogProps } from './commands/StepUpDialog.tsx';
export * from './journals/extension.tsx';
export * from './synoptics/extension.tsx';
export * from './reports/extension.tsx';
export * from './video/extension.tsx';
export * from './automations/extension.tsx';
export { useEventTitle } from './events/EventRow.tsx';
export type { JournalEventDto } from './events/model.ts';
export * from './permissions/permissions.ts';
export * from './platform.ts';
export * from './shared/errors.ts';
export { MoreFound } from './shared/MoreFound.tsx';
export * from './shared/liveStatus.ts';
export * from './shared/session.ts';
export * from './sounds/webAudio.ts';
export { operationSide, sideOf, useTabs, type LeaveGuard, type TabSide, type TabsApi } from './shell/tabs.tsx';
export { TabLink } from './shell/TabLink.tsx';
export { PickMany, type PickItem } from './reports/PickMany.tsx';
export { useDeviceReads } from './shared/queries.ts';
export { ParameterField, ParameterForm } from './reports/ParameterForm.tsx';
export { ReportPreview } from './reports/TemplatePages.tsx';
export {
  defaultsOf,
  givenParameters,
  type ParameterKind,
  type ReportParameter,
  type ReportTemplate,
} from './reports/model.ts';
export { useTypesText } from './shared/names.ts';
export { typeInfoOf, type TypeDefinition } from './shared/typeInfo.ts';
export { useReason } from './automations/hooks.ts';
export { toBadgeState } from './shared/states.ts';
