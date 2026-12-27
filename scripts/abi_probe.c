/* Copyright (c) 2026 Ioannis Brant-Ioannidis
 * SPDX-License-Identifier: MIT
 *
 * Prints sizeof and offsetof of every C struct that fbmcp-w mirrors in C#,
 * as JSON. tests/Fbmcp.Native.Tests compares the C# layouts against it, so a
 * header change in fbme, fbmp, fbma or fbmq fails the tests instead of
 * corrupting memory. Add a struct here when you mirror one in src/Fbmcp.Native.
 */
#include <stddef.h>
#include <stdio.h>

#include "fbma/fbma_c.h"
#include "fbme/fbme_c.h"
#include "fbmp/fbmp_c.h"
#include "fbmq/fbmq_c.h"

// The macro table below is aligned by hand; the formatter would break it up.
// clang-format off
static int first_struct = 1;
static int first_field = 1;

#define BEGIN(T)                                                           \
  printf("%s\n  \"%s\": {\"size\": %zu, \"fields\": {", first_struct ? "" : ",", \
         #T, sizeof(T));                                                   \
  first_struct = 0;                                                        \
  first_field = 1;
#define F(T, f)                                                     \
  printf("%s\"%s\": %zu", first_field ? "" : ", ", #f, offsetof(T, f)); \
  first_field = 0;
#define END() printf("}}");

int main(void) {
  printf("{");

  BEGIN(fbme_context_options)
  F(fbme_context_options, size) F(fbme_context_options, threads)
  F(fbme_context_options, max_open_archives)
  F(fbme_context_options, max_active_archives)
  F(fbme_context_options, max_inner_archives)
  F(fbme_context_options, memory_budget)
  F(fbme_context_options, max_cpu_percent)
  F(fbme_context_options, memory_budget_percent)
  F(fbme_context_options, max_memory_budget)
  F(fbme_context_options, license_path)
  F(fbme_context_options, license_text)
  END()

  BEGIN(fbme_license_info)
  F(fbme_license_info, size) F(fbme_license_info, state)
  F(fbme_license_info, usable) F(fbme_license_info, in_grace)
  F(fbme_license_info, expiring_soon) F(fbme_license_info, status)
  F(fbme_license_info, max_major) F(fbme_license_info, expires_at)
  F(fbme_license_info, grace_ends_at) F(fbme_license_info, customer)
  F(fbme_license_info, license_id)
  END()

  BEGIN(fbme_request)
  F(fbme_request, size) F(fbme_request, archives) F(fbme_request, archive_count)
  F(fbme_request, hint_archive_count) F(fbme_request, hint_total_bytes)
  F(fbme_request, hint_expected_entries) F(fbme_request, kind)
  F(fbme_request, folder) F(fbme_request, extensions)
  F(fbme_request, extension_count) F(fbme_request, globs)
  F(fbme_request, glob_count) F(fbme_request, path_globs)
  F(fbme_request, path_glob_count) F(fbme_request, recursive)
  F(fbme_request, case_sensitive) F(fbme_request, output)
  F(fbme_request, callback) F(fbme_request, callback_user)
  F(fbme_request, callback_serial) F(fbme_request, callback_whole_file)
  F(fbme_request, chunk_size) F(fbme_request, skip_crc_check)
  F(fbme_request, io_mode) F(fbme_request, cancel) F(fbme_request, output_dir)
  F(fbme_request, folder_layout) F(fbme_request, overwrite)
  F(fbme_request, skip_timestamps) F(fbme_request, skip_attributes)
  F(fbme_request, durable) F(fbme_request, inner_detect)
  F(fbme_request, inner_folder) F(fbme_request, inner_zip_mode)
  F(fbme_request, format) F(fbme_request, inner_format)
  END()

  BEGIN(fbme_byte_range)
  F(fbme_byte_range, offset) F(fbme_byte_range, length)
  END()

  BEGIN(fbme_file_record)
  F(fbme_file_record, size) F(fbme_file_record, type) F(fbme_file_record, path)
  F(fbme_file_record, folder) F(fbme_file_record, name)
  F(fbme_file_record, extension) F(fbme_file_record, source_file)
  F(fbme_file_record, archive_kind) F(fbme_file_record, uncompressed_size)
  F(fbme_file_record, compressed_size) F(fbme_file_record, crc32)
  F(fbme_file_record, method) F(fbme_file_record, raw_method)
  F(fbme_file_record, modified_time) F(fbme_file_record, modified_time_is_utc)
  F(fbme_file_record, attributes) F(fbme_file_record, unix_mode)
  F(fbme_file_record, is_encrypted) F(fbme_file_record, status)
  F(fbme_file_record, status_detail) F(fbme_file_record, location_kind)
  F(fbme_file_record, directly_readable) F(fbme_file_record, ranges)
  F(fbme_file_record, range_count) F(fbme_file_record, disk_path)
  F(fbme_file_record, logical_offset) F(fbme_file_record, inner_kind)
  F(fbme_file_record, inner_archive) F(fbme_file_record, inner_archive_kind)
  F(fbme_file_record, inner_archive_method)
  F(fbme_file_record, inner_archive_size)
  F(fbme_file_record, inner_archive_location_kind)
  F(fbme_file_record, inner_archive_ranges)
  F(fbme_file_record, inner_archive_range_count)
  F(fbme_file_record, inner_archive_logical_offset)
  F(fbme_file_record, format) F(fbme_file_record, inner_archive_format)
  END()

  BEGIN(fbmp_str)
  F(fbmp_str, data) F(fbmp_str, size)
  END()

  BEGIN(fbmp_record)
  F(fbmp_record, timestamp_ns) F(fbmp_record, time_flags) F(fbmp_record, flags)
  F(fbmp_record, raw) F(fbmp_record, byte_offset) F(fbmp_record, line_number)
  F(fbmp_record, input_index) F(fbmp_record, attribute_count)
  END()

  BEGIN(fbmp_options)
  F(fbmp_options, copy_strings) F(fbmp_options, line_numbers)
  F(fbmp_options, multiline) F(fbmp_options, keep_malformed)
  F(fbmp_options, assume_sorted) F(fbmp_options, default_year)
  F(fbmp_options, max_records) F(fbmp_options, encoding)
  END()

  BEGIN(fbmp_context_options)
  F(fbmp_context_options, threads) F(fbmp_context_options, memory_budget)
  F(fbmp_context_options, max_cpu_percent)
  F(fbmp_context_options, memory_budget_percent)
  F(fbmp_context_options, max_memory_budget)
  F(fbmp_context_options, license_path)
  F(fbmp_context_options, license_text)
  END()

  BEGIN(fbmp_license_info)
  F(fbmp_license_info, size) F(fbmp_license_info, state)
  F(fbmp_license_info, usable) F(fbmp_license_info, in_grace)
  F(fbmp_license_info, expiring_soon) F(fbmp_license_info, status)
  F(fbmp_license_info, max_major) F(fbmp_license_info, expires_at)
  F(fbmp_license_info, grace_ends_at) F(fbmp_license_info, customer)
  F(fbmp_license_info, license_id)
  END()

  BEGIN(fbmp_input_desc)
  F(fbmp_input_desc, kind) F(fbmp_input_desc, path)
  F(fbmp_input_desc, offsets) F(fbmp_input_desc, lengths)
  F(fbmp_input_desc, range_count) F(fbmp_input_desc, offset)
  F(fbmp_input_desc, length) F(fbmp_input_desc, codec)
  F(fbmp_input_desc, uncompressed_size) F(fbmp_input_desc, crc32)
  F(fbmp_input_desc, source_id)
  END()

  BEGIN(fbmp_span)
  F(fbmp_span, offset) F(fbmp_span, length)
  END()

  BEGIN(fbmp_attr_span)
  F(fbmp_attr_span, key) F(fbmp_attr_span, value)
  END()

  BEGIN(fbmp_batch_view)
  F(fbmp_batch_view, count) F(fbmp_batch_view, input_index)
  F(fbmp_batch_view, timestamps_ns) F(fbmp_batch_view, time_flags)
  F(fbmp_batch_view, record_flags) F(fbmp_batch_view, raw)
  F(fbmp_batch_view, byte_offsets) F(fbmp_batch_view, line_numbers)
  F(fbmp_batch_view, attr_begin) F(fbmp_batch_view, attr_count)
  F(fbmp_batch_view, attributes) F(fbmp_batch_view, attribute_total)
  F(fbmp_batch_view, base) F(fbmp_batch_view, heap)
  END()

  BEGIN(fbma_str)
  F(fbma_str, data) F(fbma_str, size)
  END()

  BEGIN(fbma_context_options)
  F(fbma_context_options, license_path) F(fbma_context_options, license_text)
  END()

  BEGIN(fbma_license_info)
  F(fbma_license_info, size) F(fbma_license_info, state)
  F(fbma_license_info, usable) F(fbma_license_info, in_grace)
  F(fbma_license_info, expiring_soon) F(fbma_license_info, status)
  F(fbma_license_info, max_major) F(fbma_license_info, expires_at)
  F(fbma_license_info, grace_ends_at) F(fbma_license_info, customer)
  F(fbma_license_info, license_id)
  END()

  BEGIN(fbma_span)
  F(fbma_span, offset) F(fbma_span, length)
  END()

  BEGIN(fbma_attr_span)
  F(fbma_attr_span, key) F(fbma_attr_span, value)
  END()

  BEGIN(fbma_batch_view)
  F(fbma_batch_view, count) F(fbma_batch_view, input_index)
  F(fbma_batch_view, timestamps_ns) F(fbma_batch_view, time_flags)
  F(fbma_batch_view, record_flags) F(fbma_batch_view, raw)
  F(fbma_batch_view, byte_offsets) F(fbma_batch_view, line_numbers)
  F(fbma_batch_view, attr_begin) F(fbma_batch_view, attr_count)
  F(fbma_batch_view, attributes) F(fbma_batch_view, attribute_total)
  F(fbma_batch_view, base) F(fbma_batch_view, heap)
  END()

  BEGIN(fbma_name_value)
  F(fbma_name_value, name) F(fbma_name_value, value)
  END()

  BEGIN(fbma_source)
  F(fbma_source, url) F(fbma_source, query) F(fbma_source, query_count)
  F(fbma_source, headers) F(fbma_source, header_count)
  F(fbma_source, allowed_hosts) F(fbma_source, allowed_host_count)
  F(fbma_source, http_hosts) F(fbma_source, http_host_count)
  F(fbma_source, ca_file) F(fbma_source, proxy)
  F(fbma_source, proxy_authorization) F(fbma_source, format)
  F(fbma_source, records) F(fbma_source, paging) F(fbma_source, paging_param)
  F(fbma_source, paging_first) F(fbma_source, paging_size_param)
  F(fbma_source, paging_size) F(fbma_source, paging_token_pointer)
  F(fbma_source, fields) F(fbma_source, field_count)
  F(fbma_source, time_field) F(fbma_source, time_unit)
  F(fbma_source, time_offset_minutes) F(fbma_source, cursor_field)
  F(fbma_source, id_field) F(fbma_source, cursor_param)
  END()

  BEGIN(fbma_limits)
  F(fbma_limits, max_pages) F(fbma_limits, max_page_bytes)
  F(fbma_limits, max_records) F(fbma_limits, connect_timeout_ms)
  F(fbma_limits, request_timeout_ms) F(fbma_limits, max_tries)
  F(fbma_limits, max_retry_wait_ms) F(fbma_limits, max_cursor_ids)
  END()

  BEGIN(fbma_read_request)
  F(fbma_read_request, after) F(fbma_read_request, after_size)
  F(fbma_read_request, has_after) F(fbma_read_request, input_index)
  END()

  BEGIN(fbmq_str)
  F(fbmq_str, data) F(fbmq_str, size)
  END()

  BEGIN(fbmq_context_options)
  F(fbmq_context_options, license_path) F(fbmq_context_options, license_text)
  END()

  BEGIN(fbmq_license_info)
  F(fbmq_license_info, size) F(fbmq_license_info, state)
  F(fbmq_license_info, usable) F(fbmq_license_info, in_grace)
  F(fbmq_license_info, expiring_soon) F(fbmq_license_info, status)
  F(fbmq_license_info, max_major) F(fbmq_license_info, expires_at)
  F(fbmq_license_info, grace_ends_at) F(fbmq_license_info, customer)
  F(fbmq_license_info, license_id)
  END()

  BEGIN(fbmq_span)
  F(fbmq_span, offset) F(fbmq_span, length)
  END()

  BEGIN(fbmq_attr_span)
  F(fbmq_attr_span, key) F(fbmq_attr_span, value)
  END()

  BEGIN(fbmq_batch_view)
  F(fbmq_batch_view, count) F(fbmq_batch_view, input_index)
  F(fbmq_batch_view, timestamps_ns) F(fbmq_batch_view, time_flags)
  F(fbmq_batch_view, record_flags) F(fbmq_batch_view, raw)
  F(fbmq_batch_view, byte_offsets) F(fbmq_batch_view, line_numbers)
  F(fbmq_batch_view, attr_begin) F(fbmq_batch_view, attr_count)
  F(fbmq_batch_view, attributes) F(fbmq_batch_view, attribute_total)
  F(fbmq_batch_view, base) F(fbmq_batch_view, heap)
  END()

  BEGIN(fbmq_source)
  F(fbmq_source, driver) F(fbmq_source, connection) F(fbmq_source, table)
  F(fbmq_source, columns) F(fbmq_source, column_count) F(fbmq_source, query)
  F(fbmq_source, time_column) F(fbmq_source, time_unit)
  F(fbmq_source, time_offset_minutes) F(fbmq_source, cursor_column)
  END()

  BEGIN(fbmq_read_request)
  F(fbmq_read_request, after) F(fbmq_read_request, after_size)
  F(fbmq_read_request, has_after) F(fbmq_read_request, max_rows)
  F(fbmq_read_request, input_index)
  END()

  printf("\n}\n");
  return 0;
}
