using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Tickbird.Core.Data
{
    /// <summary>
    /// Stores information about a presently running query on the InfluxDB server.
    /// </summary>
    public class RunningQuery
    {
        #region Fields

        #endregion Fields

        #region Properties

        /// <summary>
        /// The query's process ID.
        /// </summary>
        public int PID { get; private set; }

        /// <summary>What <see cref="DatabaseClient.KillQueryAsync(string)"/> takes: the PID as text, or the id of a task.</summary>
        public string Id { get; private set; }

        /// <summary>
        /// The database the query is running against.
        /// </summary>
        public string Database { get; private set; }

        /// <summary>
        /// How long the query has been running on the server.
        /// </summary>
        public string Duration { get; private set; }

        /// <summary>
        /// The body of the query that is running.
        /// </summary>
        public string Query { get; private set; }

        #endregion Properties

        #region Constructors

        public RunningQuery(int pid, string database, string durartion, string query)
        {
            PID = pid;
            Id = pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Database = database;
            Duration = durartion;
            Query = query;
        }

        /// <summary>A query or task whose id is not a number (an Elasticsearch task: <c>node:1234</c>).</summary>
        public RunningQuery(string id, string database, string duration, string query)
        {
            Id = id;
            Database = database;
            Duration = duration;
            Query = query;
        }

        #endregion Constructors

        #region Methods

        #endregion Methods
    }
}
