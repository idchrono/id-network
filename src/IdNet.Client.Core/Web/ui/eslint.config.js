// Flat config: recommended JS + typescript-eslint recommended + react-hooks recommended. `npm run lint` lints src/ (tests included).
import js from "@eslint/js";
import tseslint from "typescript-eslint";
import reactHooks from "eslint-plugin-react-hooks";

export default tseslint.config(
  js.configs.recommended,
  ...tseslint.configs.recommended,
  {
    files: ["**/*.{ts,tsx}"],
    plugins: { "react-hooks": reactHooks },
    rules: reactHooks.configs.recommended.rules,
    linterOptions: { reportUnusedDisableDirectives: "error" }, // an eslint-disable whose rule doesn't fire there fails lint
  },
);
