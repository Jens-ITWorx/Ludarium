import { Component } from "react";
import type { ErrorInfo, ReactNode } from "react";
import { LoadFailure } from "./Overlay";

type Props = {
  /** Shown in the heading, e.g. "Attention". */
  area: string;
  /** Called before the boundary resets, so the caller can recreate a lazily loaded route. */
  onRetry?: () => void;
  children: ReactNode;
};
type State = { error: Error | null };

/**
 * Contains a failure to one workspace.
 *
 * Without it, a route that threw while rendering — or whose code chunk failed to download after an
 * update — unmounted the whole application and left a blank page, navigation included. The shell
 * stays usable and the failed area explains itself and offers a retry.
 */
export class RouteErrorBoundary extends Component<Props, State> {
  state: State = { error: null };

  static getDerivedStateFromError(error: unknown): State {
    return { error: error instanceof Error ? error : new Error(String(error)) };
  }

  componentDidCatch(error: Error, info: ErrorInfo) {
    console.error(`Ludarium could not render ${this.props.area}.`, error, info.componentStack);
  }

  private retry = () => {
    this.props.onRetry?.();
    this.setState({ error: null });
  };

  render() {
    const { error } = this.state;
    if (!error) return this.props.children;
    const chunk = /dynamically imported module|Importing a module script failed|error loading dynamically|Failed to fetch/i.test(error.message);
    return (
      <div className="route-failure" role="alert">
        <LoadFailure
          title={`${this.props.area} couldn’t be displayed`}
          text={chunk
            ? "This part of Ludarium could not be downloaded. The server may have been updated or the connection dropped. Your archive is unaffected."
            : "Something went wrong while showing this page. Your archive is unaffected, and the rest of Ludarium keeps working."}
          onRetry={this.retry}
        />
      </div>
    );
  }
}
