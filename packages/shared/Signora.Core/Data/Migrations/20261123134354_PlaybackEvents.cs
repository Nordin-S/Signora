using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Signora.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class PlaybackEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // playback_event is partitioned and has no foreign keys (database-schema.md §2.7), so its DDL is raw SQL
            // (the model maps it read-only with ExcludeFromMigrations); ingest writes it with a multi-row INSERT.
            migrationBuilder.Sql("""
                CREATE TABLE playback_event (
                  id                uuid NOT NULL,
                  organization_id   uuid NOT NULL,
                  device_id         uuid NOT NULL,
                  deployment_id     uuid NOT NULL,
                  manifest_hash     text NOT NULL,
                  item_id           uuid NOT NULL,
                  advertisement_id  uuid NOT NULL,
                  asset_checksum    text NOT NULL,
                  started_at        timestamptz NOT NULL,
                  ended_at          timestamptz NOT NULL,
                  duration_ms       integer NOT NULL,
                  status            text NOT NULL,
                  error_code        text NULL,
                  clock_synced      boolean NOT NULL,
                  received_at       timestamptz NOT NULL DEFAULT now(),
                  CONSTRAINT playback_event_pkey PRIMARY KEY (id, started_at),
                  CONSTRAINT playback_event_status_check CHECK (status IN ('completed','interrupted','failed'))
                ) PARTITION BY RANGE (started_at);

                -- Catches the outliers of devices whose clock was not synced.
                CREATE TABLE playback_event_default PARTITION OF playback_event DEFAULT;

                CREATE INDEX playback_event_ad_time_idx ON playback_event (organization_id, advertisement_id, started_at);
                CREATE INDEX playback_event_device_time_idx ON playback_event (device_id, started_at);
                """);

            // The worker connects as signora_app, which may neither create nor drop tables. The partition job calls this
            // function, which runs as its owner, signora_owner (the migration role). Because it runs with the owner's
            // rights it trusts nothing the caller can influence: it uses no temporary object, resolves every name in
            // pg_catalog or public (pg_temp last), qualifies the tables it touches, and refuses arguments outside what
            // the job passes. It is idempotent, and the advisory lock makes two overlapping runs take turns.
            migrationBuilder.Sql("""
                CREATE FUNCTION playback_event_maintain(p_months_ahead integer, p_retention_months integer)
                RETURNS TABLE (created integer, dropped integer, deleted bigint)
                LANGUAGE plpgsql
                SECURITY DEFINER
                SET search_path = pg_catalog, public, pg_temp
                AS $fn$
                DECLARE
                  v_now        timestamptz := now();
                  v_month      timestamp := date_trunc('month', now() AT TIME ZONE 'UTC');
                  v_cutoff     timestamptz;
                  v_start      timestamptz;
                  v_end        timestamptz;
                  v_name       text;
                  v_child      record;
                  v_created    integer := 0;
                  v_dropped    integer := 0;
                  v_deleted    bigint := 0;
                BEGIN
                  IF p_months_ahead IS NULL OR p_months_ahead NOT BETWEEN 0 AND 12 THEN
                    RAISE EXCEPTION 'p_months_ahead must be between 0 and 12';
                  END IF;
                  IF p_retention_months IS NULL OR p_retention_months NOT BETWEEN 13 AND 120 THEN
                    RAISE EXCEPTION 'p_retention_months must be between 13 and 120';
                  END IF;
                  v_cutoff := v_now - make_interval(months => p_retention_months);

                  PERFORM pg_advisory_xact_lock(hashtext('playback_event_maintain'));

                  -- Create the partitions of this month and of the months ahead.
                  FOR i IN 0..p_months_ahead LOOP
                    v_start := (v_month + make_interval(months => i)) AT TIME ZONE 'UTC';
                    v_end := (v_month + make_interval(months => i + 1)) AT TIME ZONE 'UTC';
                    v_name := 'playback_event_' || to_char(v_month + make_interval(months => i), 'YYYY_MM');
                    CONTINUE WHEN to_regclass(format('public.%I', v_name)) IS NOT NULL;

                    -- A partition cannot be attached over rows the default partition holds (an outlier from a clock that
                    -- ran ahead). Build the month as a table of its own, move those rows into it, then attach it. The
                    -- parent is locked before the default partition, the order an insert takes them in.
                    LOCK TABLE public.playback_event IN ACCESS EXCLUSIVE MODE;
                    LOCK TABLE public.playback_event_default IN ACCESS EXCLUSIVE MODE;
                    EXECUTE format('CREATE TABLE public.%I (LIKE public.playback_event_default INCLUDING DEFAULTS INCLUDING CONSTRAINTS)', v_name);
                    EXECUTE format(
                      'WITH moved AS (DELETE FROM public.playback_event_default WHERE started_at >= %L AND started_at < %L RETURNING *) '
                      'INSERT INTO public.%I SELECT * FROM moved', v_start, v_end, v_name);
                    EXECUTE format('ALTER TABLE public.playback_event ATTACH PARTITION public.%I FOR VALUES FROM (%L) TO (%L)', v_name, v_start, v_end);
                    v_created := v_created + 1;
                  END LOOP;

                  -- Drop the partitions that end before the retention cutoff.
                  FOR v_child IN
                    SELECT c.relname
                    FROM pg_inherits i
                    JOIN pg_class c ON c.oid = i.inhrelid
                    WHERE i.inhparent = 'public.playback_event'::regclass
                      AND c.relname ~ '^playback_event_[0-9]{4}_[0-9]{2}$'
                  LOOP
                    v_end := (to_date(substr(v_child.relname, 16), 'YYYY_MM') + interval '1 month')::timestamp AT TIME ZONE 'UTC';
                    IF v_end <= v_cutoff THEN
                      EXECUTE format('ALTER TABLE public.playback_event DETACH PARTITION public.%I', v_child.relname);
                      EXECUTE format('DROP TABLE public.%I', v_child.relname);
                      v_dropped := v_dropped + 1;
                    END IF;
                  END LOOP;

                  DELETE FROM public.playback_event_default WHERE received_at < v_cutoff;
                  GET DIAGNOSTICS v_deleted = ROW_COUNT;

                  RETURN QUERY SELECT v_created, v_dropped, v_deleted;
                END
                $fn$;

                REVOKE ALL ON FUNCTION playback_event_maintain(integer, integer) FROM PUBLIC;
                GRANT EXECUTE ON FUNCTION playback_event_maintain(integer, integer) TO signora_app;

                -- The current and the next month, so that events have a partition from the first request.
                SELECT * FROM playback_event_maintain(1, 13);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP FUNCTION playback_event_maintain(integer, integer);
                DROP TABLE playback_event;
                """);
        }
    }
}
