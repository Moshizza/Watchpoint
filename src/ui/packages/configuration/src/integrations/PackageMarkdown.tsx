import Markdown from 'react-markdown';
import rehypeSanitize from 'rehype-sanitize';

/**
 * Documentation of a package, which is text from outside: no HTML, no images, links only to http(s) (UIF §7.1).
 * Loaded on demand (`lazy`): the Markdown parser is large and only this page needs it.
 */
export default function PackageMarkdown(props: { text: string }) {
  return (
    <Markdown
      skipHtml
      rehypePlugins={[rehypeSanitize]}
      components={{
        // Relative links point into the package and remote images would leak that the page was opened.
        a: ({ href, children }) =>
          href !== undefined && /^https?:/.test(href) ? (
            <a href={href} target="_blank" rel="noreferrer noopener" className="underline">
              {children}
            </a>
          ) : (
            <span>{children}</span>
          ),
        img: ({ alt }) => <span>{alt}</span>,
      }}
    >
      {props.text}
    </Markdown>
  );
}
