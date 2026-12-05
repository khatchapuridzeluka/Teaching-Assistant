import { Lock, LogIn } from "lucide-react";
import { useSearchParams } from "react-router";
import { signInUrl } from "../api/client";
import { buttonClass, Card } from "../components/ui";

const errors: Record<string, string> = {
  "not-allowed": "This Google account is not allowed to use the Teaching Assistant. Sign in with the teacher's account.",
  failed: "Google sign-in did not complete. Try again.",
};

export function SignInPage() {
  const [params] = useSearchParams();
  const returnUrl = params.get("returnUrl") ?? "/";
  const error = errors[params.get("error") ?? ""];

  return (
    <div className="flex h-dvh items-center justify-center bg-paper px-4">
      <Card className="w-full max-w-[380px] px-6 py-6">
        <div className="flex items-center gap-2.5">
          <Lock className="h-5 w-5 text-accent" />
          <h1 className="text-lg font-semibold text-ink">Teaching Assistant</h1>
        </div>
        <p className="mt-2 text-sm text-ink-muted">Sign in with the teacher's Google account to continue.</p>
        {error && <p className="mt-4 rounded-md bg-danger-tint px-3 py-2 text-sm text-danger-ink">{error}</p>}
        <a href={signInUrl(returnUrl)} className={buttonClass("primary", false, "mt-5 w-full")}>
          <LogIn className="h-4 w-4" />
          Sign in with Google
        </a>
      </Card>
    </div>
  );
}
