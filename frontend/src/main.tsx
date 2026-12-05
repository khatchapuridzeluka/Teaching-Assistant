import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { MutationCache, QueryCache, QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { createBrowserRouter, RouterProvider } from "react-router";
import "./index.css";
import "./monaco";
import { ApiError } from "./api/client";
import { RequireSignIn } from "./components/RequireSignIn";
import { AssignmentTitle, CourseName, type CrumbHandle, Layout } from "./components/Layout";
import { courseSections, workspaceSections } from "./navigation";
import { AssignmentPage } from "./pages/AssignmentPage";
import { AssignmentsPage } from "./pages/AssignmentsPage";
import { ComingSoonPage } from "./pages/ComingSoonPage";
import { CourseOverviewPage } from "./pages/CourseOverviewPage";
import { CommonMistakesPage } from "./pages/CommonMistakesPage";
import { HomePage } from "./pages/HomePage";
import { DraftsPage } from "./pages/DraftsPage";
import { GradebookPage } from "./pages/GradebookPage";
import { InstructionsPage } from "./pages/InstructionsPage";
import { ReviewQueuePage } from "./pages/ReviewQueuePage";
import { RubricLegacyRedirect, RubricPolicyPage } from "./pages/RubricPolicyPage";
import { EvaluationPage } from "./pages/EvaluationPage";
import { SystemPage } from "./pages/SystemPage";
import { SettingsPage } from "./pages/SettingsPage";
import { SignInPage } from "./pages/SignInPage";
import { StudentMistakesPage } from "./pages/StudentMistakesPage";
import { StudentOverviewPage } from "./pages/StudentOverviewPage";
import { StudentStrengthsPage } from "./pages/StudentStrengthsPage";
import { StudentsPage } from "./pages/StudentsPage";

const onUnauthorized = (error: Error) => {
  const wasSignedIn = queryClient.getQueryData(["auth", "me"]) !== undefined;
  if (error instanceof ApiError && error.status === 401 && wasSignedIn) {
    queryClient.removeQueries({ queryKey: ["auth", "me"], exact: true });
    window.location.assign(`/sign-in?returnUrl=${encodeURIComponent(window.location.pathname + window.location.search)}`);
  }
};

const queryClient: QueryClient = new QueryClient({
  queryCache: new QueryCache({ onError: onUnauthorized }),
  mutationCache: new MutationCache({ onError: onUnauthorized }),
  defaultOptions: {
    queries: { staleTime: 60_000, refetchOnWindowFocus: false, retry: 1 },
  },
});

const router = createBrowserRouter([
  { path: "/sign-in", element: <SignInPage /> },
  {
    element: (
      <RequireSignIn>
        <Layout />
      </RequireSignIn>
    ),
    handle: { crumbs: () => [{ label: "Home", to: "/" }] } satisfies CrumbHandle,
    children: [
      { path: "/", element: <HomePage /> },
      {
        path: "/courses/:courseId",
        handle: {
          crumbs: ({ courseId }) => [{ label: <CourseName courseId={courseId!} />, to: `/courses/${courseId}` }],
        } satisfies CrumbHandle,
        children: [
          { index: true, element: <CourseOverviewPage /> },
          {
            path: "assignments",
            handle: {
              crumbs: ({ courseId }) => [{ label: "Assignments", to: `/courses/${courseId}/assignments` }],
            } satisfies CrumbHandle,
            children: [
              { index: true, element: <AssignmentsPage /> },
              {
                path: ":assignmentId",
                handle: {
                  crumbs: ({ courseId, assignmentId }) => [
                    {
                      label: <AssignmentTitle courseId={courseId!} assignmentId={assignmentId!} />,
                      to: `/courses/${courseId}/assignments/${assignmentId}`,
                    },
                  ],
                } satisfies CrumbHandle,
                children: [
                  { index: true, element: <AssignmentPage /> },
                  {
                    path: "instructions",
                    element: <InstructionsPage />,
                    handle: { crumbs: () => [{ label: "Instructions" }] } satisfies CrumbHandle,
                  },
                ],
              },
            ],
          },
          {
            path: "students",
            element: <StudentsPage />,
            handle: { crumbs: () => [{ label: "Students" }] } satisfies CrumbHandle,
          },
          {
            path: "students/:userId/overview",
            element: <StudentOverviewPage />,
            handle: {
              crumbs: ({ courseId }) => [{ label: "Students", to: `/courses/${courseId}/students` }, { label: "Overview" }],
            } satisfies CrumbHandle,
          },
          {
            path: "students/:userId/mistakes",
            element: <StudentMistakesPage />,
            handle: {
              crumbs: ({ courseId }) => [{ label: "Students", to: `/courses/${courseId}/students` }, { label: "Mistakes" }],
            } satisfies CrumbHandle,
          },
          {
            path: "students/:userId/strengths",
            element: <StudentStrengthsPage />,
            handle: {
              crumbs: ({ courseId }) => [{ label: "Students", to: `/courses/${courseId}/students` }, { label: "Strengths" }],
            } satisfies CrumbHandle,
          },
          {
            path: "drafts",
            element: <DraftsPage />,
            handle: { crumbs: () => [{ label: "AI drafts" }] } satisfies CrumbHandle,
          },
          {
            path: "mistakes",
            element: <CommonMistakesPage />,
            handle: { crumbs: () => [{ label: "Common mistakes" }] } satisfies CrumbHandle,
          },
          {
            path: "rubric",
            element: <RubricPolicyPage />,
            handle: { crumbs: () => [{ label: "Rubric & policy" }] } satisfies CrumbHandle,
          },
          { path: "rubric/*", element: <RubricLegacyRedirect /> },
          {
            path: "gradebook",
            element: <GradebookPage />,
            handle: { crumbs: () => [{ label: "Gradebook" }] } satisfies CrumbHandle,
          },
          ...courseSections
            .filter((section) => !section.ready)
            .map((section) => ({
              path: section.path,
              element: <ComingSoonPage section={section} />,
              handle: { crumbs: () => [{ label: section.label }] } satisfies CrumbHandle,
            })),
        ],
      },
      {
        path: "/system",
        element: <SystemPage />,
        handle: { crumbs: () => [{ label: "System" }] } satisfies CrumbHandle,
      },
      {
        path: "/evaluation",
        element: <EvaluationPage />,
        handle: { crumbs: () => [{ label: "Evaluation" }] } satisfies CrumbHandle,
      },
      {
        path: "/review",
        element: <ReviewQueuePage />,
        handle: { crumbs: () => [{ label: "Review queue" }] } satisfies CrumbHandle,
      },
      ...workspaceSections
        .filter((section) => !section.ready)
        .map((section) => ({
          path: `/${section.path}`,
          element: <ComingSoonPage section={section} />,
          handle: { crumbs: () => [{ label: section.label }] } satisfies CrumbHandle,
        })),
      {
        path: "/settings",
        element: <SettingsPage />,
        handle: { crumbs: () => [{ label: "Settings" }] } satisfies CrumbHandle,
      },
    ],
  },
]);

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <QueryClientProvider client={queryClient}>
      <RouterProvider router={router} />
    </QueryClientProvider>
  </StrictMode>,
);
