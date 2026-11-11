// @idnet/ui — shared design themes (see ./themes.css, the one token home for both web SPAs) plus, from
// plan #52 task 04, the first shared primitives (Button, Input/Field). Stories live next to each
// component (*.stories.tsx, picked up by the root .storybook config); the README arrives with task 06.
// Source-only package: the apps' Vite builds and tsc read these sources through the npm workspace,
// so nothing here is compiled ahead of them.
// CSS is NEVER imported from this module (the apps' tsc/vitest consume it): consumers import
// "@idnet/ui/themes.css" and "@idnet/ui/ui.css" explicitly, in that order, before app styles.
// The single exception is the LogConsole family (plan #66 P6): its LogConsole.css belongs to the
// component and rides in through the components' own `import "./LogConsole.css"`, like any app
// component's stylesheet — it is not a shared layer and is never imported by hand.
export { AppHeader } from "./components/AppHeader";
export type { AppHeaderProps } from "./components/AppHeader";
export { ApplyBadge } from "./components/ApplyBadge";
export type { ApplyBadgeProps, ApplyKind } from "./components/ApplyBadge";
export { Badge } from "./components/Badge";
export type { BadgeProps, BadgeTone } from "./components/Badge";
export { Banner } from "./components/Banner";
export type { BannerProps } from "./components/Banner";
export { Button } from "./components/Button";
export type { ButtonProps, ButtonVariant } from "./components/Button";
export { Card } from "./components/Card";
export type { CardProps } from "./components/Card";
export { Checkbox } from "./components/Checkbox";
export type { CheckboxProps } from "./components/Checkbox";
export { ChipGroup } from "./components/ChipGroup";
export type { ChipGroupProps, ChipOption } from "./components/ChipGroup";
export { ConfirmProvider, useConfirm } from "./components/Confirm";
export type { ConfirmOptions } from "./components/Confirm";
export { ConnState } from "./components/ConnState";
export type { ConnStateKind, ConnStateProps } from "./components/ConnState";
export { CopyButton, copyText, useCopyText } from "./components/CopyButton";
export type { CopyButtonProps } from "./components/CopyButton";
export { Dot } from "./components/Dot";
export type { DotProps, DotState } from "./components/Dot";
export { EmptyState } from "./components/EmptyState";
export type { EmptyStateProps } from "./components/EmptyState";
export { Field } from "./components/Field";
export type { FieldProps } from "./components/Field";
export { FieldRow } from "./components/FieldRow";
export type { FieldRowProps } from "./components/FieldRow";
export { fmtBytes, fmtRate, relTime } from "./format";
export { Hint } from "./components/Hint";
export type { HintProps } from "./components/Hint";
export { CheckIcon, ChevronDownIcon, ChevronRightIcon, ChevronUpIcon, CopyIcon, DownloadIcon, HelpIcon, Icon, PencilIcon, PlusIcon, SearchIcon, ShieldOffIcon, TrashIcon } from "./components/Icon";
export type { IconProps } from "./components/Icon";
export { IconButton } from "./components/IconButton";
export type { IconButtonProps } from "./components/IconButton";
export { Input } from "./components/Input";
export { highlight } from "./logconsole/highlight";
export { LogConsole, entryKey, LOG_ROW_HEIGHT } from "./logconsole/LogConsole";
export type { LogConsoleFollow, LogConsoleProps } from "./logconsole/LogConsole";
export { LogManagement } from "./logconsole/LogManagement";
export type { LogManagementProps } from "./logconsole/LogManagement";
export { ALL_LEVELS, buildParams, defaultQueryState, parseQuery, resolveWindow, serializeQuery } from "./logconsole/queryState";
export type { ConsoleQueryState, TimePreset } from "./logconsole/queryState";
export type { Fetcher, LogLevelToken, PageParams, PageResult, WireLogEntry } from "./logconsole/types";
export type { InputProps, InputVariant } from "./components/Input";
export { focusables, Modal } from "./components/Modal";
export type { ModalProps } from "./components/Modal";
export { ModalFooter } from "./components/ModalFooter";
export type { ModalFooterProps } from "./components/ModalFooter";
export { RowGrid, RowsGrid, RowSpan } from "./components/RowsGrid";
export type { RowGridProps, RowsGridProps } from "./components/RowsGrid";
export { GridToolbar } from "./components/GridToolbar";
export type { GridToolbarProps } from "./components/GridToolbar";
export { MonoBlock } from "./components/MonoBlock";
export type { MonoBlockProps, MonoBlockVariant } from "./components/MonoBlock";
export { NavBar } from "./components/NavBar";
export type { NavBarItem, NavBarProps } from "./components/NavBar";
export { Overlay } from "./components/Overlay";
export type { OverlayProps } from "./components/Overlay";
export { ReadOnlyLine } from "./components/ReadOnlyLine";
export type { ReadOnlyLineProps } from "./components/ReadOnlyLine";
export { Select } from "./components/Select";
export type { SelectProps } from "./components/Select";
export { Section } from "./components/Section";
export type { SectionProps } from "./components/Section";
export { SectionHead } from "./components/SectionHead";
export type { SectionHeadProps } from "./components/SectionHead";
export { SettingLine } from "./components/SettingLine";
export type { SettingLineProps } from "./components/SettingLine";
export { ShaCell } from "./components/ShaCell";
export type { ShaCellProps } from "./components/ShaCell";
export { Spinner } from "./components/Spinner";
export type { SpinnerProps } from "./components/Spinner";
export { Sparkline } from "./components/Sparkline";
export type { SparklineProps, SparklineSeries } from "./components/Sparkline";
export { StatTile } from "./components/StatTile";
export type { StatTileProps } from "./components/StatTile";
export { Table } from "./components/Table";
export type { TableProps } from "./components/Table";
export { TableWrap } from "./components/TableWrap";
export type { TableWrapProps } from "./components/TableWrap";
export { Td } from "./components/Td";
export type { TdProps } from "./components/Td";
export { Text } from "./components/Text";
export type { TextProps, TextTone } from "./components/Text";
export { Textarea } from "./components/Textarea";
export { Th } from "./components/Th";
export type { ThProps } from "./components/Th";
export { addToast, TOAST_MS, Toasts, useToasts } from "./components/Toasts";
export type { ToastItem, ToastsProps } from "./components/Toasts";
export { TokenGate } from "./components/TokenGate";
export type { TokenGateProps } from "./components/TokenGate";
export { Tr } from "./components/Tr";
export type { TrProps } from "./components/Tr";
export { TrSection } from "./components/TrSection";
export type { TrSectionProps } from "./components/TrSection";
export type { TextareaProps } from "./components/Textarea";
