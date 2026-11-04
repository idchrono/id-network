// @idnet/ui — shared design themes (see ./themes.css, the one token home for both web SPAs) plus, from
// plan #52 task 04, the first shared primitives (Button, Input/Field). Stories live next to each
// component (*.stories.tsx, picked up by the root .storybook config); the README arrives with task 06.
// Source-only package: the apps' Vite builds and tsc read these sources through the npm workspace,
// so nothing here is compiled ahead of them.
// CSS is NEVER imported from this module (the apps' tsc/vitest consume it): consumers import
// "@idnet/ui/themes.css" and "@idnet/ui/ui.css" explicitly, in that order, before app styles.
export { Button } from "./components/Button";
export type { ButtonProps, ButtonVariant } from "./components/Button";
export { Field } from "./components/Field";
export type { FieldProps } from "./components/Field";
export { Input } from "./components/Input";
export type { InputProps, InputVariant } from "./components/Input";
export { NavBar } from "./components/NavBar";
export type { NavBarItem, NavBarProps } from "./components/NavBar";
export { Sparkline } from "./components/Sparkline";
export type { SparklineProps, SparklineSeries } from "./components/Sparkline";
