package jp.cradle.link;

import android.content.ContentResolver;
import android.database.Cursor;
import android.net.Uri;
import android.provider.DocumentsContract;

import java.io.InputStream;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;

final class LogExport {
    private static final String LOG_NAME = "start-cradle.log";

    private LogExport() { }

    static String write(ContentResolver resolver, Uri destination, Uri folder, String appEvents) {
        Uri serverLog = null;
        if (folder != null) {
            try {
                serverLog = findLog(resolver, folder);
            } catch (Exception ignored) { }
        }

        try (InputStream in = serverLog == null ? null : resolver.openInputStream(serverLog);
             OutputStream out = resolver.openOutputStream(destination, "wt")) {
            if (out == null) return "Log export failed";
            out.write(("Infinite Loop diagnostics\n\nApp events\n" + appEvents + "\n\nServer log\n")
                .getBytes(StandardCharsets.UTF_8));
            if (in == null) {
                out.write("Server log unavailable.\n".getBytes(StandardCharsets.UTF_8));
                return "App log exported";
            }
            byte[] buffer = new byte[8192];
            int count;
            while ((count = in.read(buffer)) != -1) out.write(buffer, 0, count);
            return "Logs exported";
        } catch (Exception ignored) {
            return "Log export failed";
        }
    }

    private static Uri findLog(ContentResolver resolver, Uri folder) {
        Uri children = DocumentsContract.buildChildDocumentsUriUsingTree(folder,
            DocumentsContract.getTreeDocumentId(folder));
        String[] columns = {DocumentsContract.Document.COLUMN_DOCUMENT_ID,
            DocumentsContract.Document.COLUMN_DISPLAY_NAME};
        try (Cursor cursor = resolver.query(children, columns, null, null, null)) {
            while (cursor != null && cursor.moveToNext()) {
                if (LOG_NAME.equals(cursor.getString(1))) {
                    return DocumentsContract.buildDocumentUriUsingTree(folder, cursor.getString(0));
                }
            }
        }
        return null;
    }

}
